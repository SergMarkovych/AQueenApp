using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.BackgroundTasks
{
    // AB#537: on host startup, re-enqueue runs that were interrupted by a previous
    // shutdown or hard kill so the executor re-drives them. Resume is side-effect
    // safe because re-running with the same runId replays the durable activity
    // journal (AB#528) rather than re-executing landed activities.
    //
    // Runs once at startup (StartAsync) — a fresh queue each restart means no
    // cross-restart duplicate enqueue, and each candidate is enqueued exactly once.
    //
    // AB#828: the same pass then closes every Running row it did NOT re-enqueue —
    // completed from its outcome.json when the run had recorded one its ledger backs
    // and whose signature verifies (AB#832),
    // else Failed / "Interrupted (not resumable)" (or "Ledger failed verification" when
    // the ledger is why): nothing will ever drive it again, so it must not read as
    // Running. Resume is decided first, so the two never disagree.
    //
    // AB#838: a row still Pending (queued, never claimed) is re-enqueued after the
    // resumed runs, oldest first, when it was created within
    // RunResumption:PendingRequeueWindow; an older one is Failed with
    // "stale_pending_on_restart" (conditioned on Pending), never both. Re-enqueueing
    // writes nothing to the row, so a boot that dies before the executor claims it
    // enqueues it once more on the next start (the queue starts empty); a row already
    // failed here is no longer Pending and is only owed its notice.
    //
    // ADR-0021 D1: a resumed or re-enqueued run gets its channel / topic / owner-bound
    // caches back from its binding before it is enqueued. No other run is restored: it
    // is never re-driven, so restoring it would leave it "active" forever. After
    // the close pass, a background drain sends the notice a bound run is still owed
    // when it ended within MissedNoticeLookback (the host died first) or was
    // interrupted and not resumed here. StartAsync does not wait for it.
    //
    // ADR-0021 D3: a Paused run is never re-enqueued here; see HandlePausedRunsAsync.
    //
    // AB#882: a kill mid-step cuts the journal back to the step's start, so the replay makes
    // that step's model call again and the budget never sees the cut one. So every resume of a
    // run that was mid-step at the restart (Running, or Stopped "Interrupted": run code runs as
    // the host's user, so it can stop the host gracefully as easily as kill it) is counted in
    // the run index before the run is queued, and past RunResumption:MaxResumes the run fails
    // instead. A Pending row is never counted: it was not claimed since it was queued, so no
    // step ran.
    public sealed class RunResumptionService(
        IRunIndex runIndex,
        RunStore runStore,
        RunQueue queue,
        IRunChannelMap channelMap,
        IRunTopicMap topicMap,
        IRunBindingStore bindingStore,
        IRunCompletionNotifier completionNotifier,
        IRunPauseService pauses,
        IServiceScopeFactory scopeFactory,
        IOptions<InboxConsumerOptions> inboxOptions,
        IOptions<RunResumptionOptions> resumptionOptions,
        TimeProvider clock,
        ILogger<RunResumptionService> logger) : IHostedService, IDisposable
    {
        internal static readonly TimeSpan MissedNoticeLookback = TimeSpan.FromHours(24);

        private readonly InboxConsumerOptions _inboxOptions = inboxOptions.Value;
        private readonly TimeSpan _pendingRequeueWindow = resumptionOptions.Value.PendingRequeueWindow;
        private readonly int _maxResumes = resumptionOptions.Value.MaxResumes;
        private readonly CancellationTokenSource _stopping = new();

        internal TimeSpan NoticeTimeout { get; set; } = RunChannelBinder.CommsCallTimeout;

        // A notice still unsent when the drain hits this cap waits for the next start.
        internal TimeSpan NoticeDrainCap { get; set; } = TimeSpan.FromMinutes(1);

        internal Task NoticeDrain { get; private set; } = Task.CompletedTask;

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "Startup resumption is best-effort: a scan failure must not "
                + "prevent the host from starting and draining freshly submitted runs.")]
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                var (awaitingNotice, resumed) = await ResumeInterruptedRunsAsync(cancellationToken).ConfigureAwait(false);
                NoticeDrain = Task.Run(() => DrainMissedNoticesAsync(awaitingNotice, resumed, _stopping.Token), CancellationToken.None);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Run resumption scan failed; continuing host startup.");
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
            try
            {
                await NoticeDrain.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Host stop did not wait for the missed-notice drain to finish.");
            }
        }

        public void Dispose() => _stopping.Dispose();

        private async Task<(IReadOnlyCollection<RunBinding> AwaitingNotice, HashSet<string> Resumed)> ResumeInterruptedRunsAsync(CancellationToken ct)
        {
            var records = runIndex.GetAll();
            var awaitingNotice = AwaitingNotice(records);
            var resumed = new HashSet<string>(StringComparer.Ordinal);
            var notResumed = new List<(RunRecord Record, string Reason)>();
            foreach (var record in records)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    if (await TryResumeAsync(record, awaitingNotice.GetValueOrDefault(record.RunId), notResumed, ct).ConfigureAwait(false))
                    {
                        resumed.Add(record.RunId);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // One bad row must not cost the rest of the scan (or the close pass).
                    logger.LogError(ex, "Resumption scan failed for run {RunId}; it is not resumed.", record.RunId);
                    AddIfRunning(notResumed, record, RunInterruption.NotResumableReason);
                }
            }

            if (resumed.Count > 0)
            {
                logger.LogInformation("Startup resumption re-enqueued {Count} interrupted run(s).", resumed.Count);
            }

            await HandlePausedRunsAsync(records, awaitingNotice, resumed, ct).ConfigureAwait(false);
            await RequeuePendingRunsAsync(records, awaitingNotice, resumed, ct).ConfigureAwait(false);
            await CloseNotResumedRunsAsync(notResumed, ct).ConfigureAwait(false);
            return (awaitingNotice.Values, resumed);
        }

        // The bindings still owed a completion notice, by run id (a binding whose run row
        // is gone is ignored).
        private Dictionary<string, RunBinding> AwaitingNotice(IReadOnlyList<RunRecord> records)
        {
            var runIds = new HashSet<string>(records.Select(r => r.RunId), StringComparer.Ordinal);
            return bindingStore.GetAwaitingCompletionNotice()
                .Where(b => runIds.Contains(b.RunId))
                .ToDictionary(b => b.RunId, StringComparer.Ordinal);
        }

        // ADR-0021 D3: a Paused run is not re-enqueued (it would only park again). An
        // expired one is stopped, and the drain then sends its completion notice. One whose
        // answer is already journaled crashed between the resume's journal write and its
        // status write: it is put back to Pending and enqueued, finishing that resume. Any
        // other gets its binding back, so an answer sent after the restart still routes.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "One bad Paused row must not cost the rest of the pass or host startup.")]
        private async Task HandlePausedRunsAsync(
            IReadOnlyList<RunRecord> records, Dictionary<string, RunBinding> awaitingNotice, HashSet<string> resumed, CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            foreach (var record in records.Where(r => r.Status == RunStatus.Paused))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await HandlePausedRunAsync(record, awaitingNotice.GetValueOrDefault(record.RunId), resumed, now, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Startup pass failed for Paused run {RunId}; it stays Paused.", record.RunId);
                }
            }
        }

        private async Task HandlePausedRunAsync(RunRecord record, RunBinding binding, HashSet<string> resumed, DateTimeOffset now, CancellationToken ct)
        {
            if (record.Pause is not { } pause || pause.IsExpired(now) || !Ulid.TryParse(record.RunId, out var runUlid))
            {
                if (runIndex.MarkStopped(record.RunId, RunInterruption.PauseExpiredReason, RunStopReason.NoAnswer, RunStatus.Paused))
                {
                    logger.LogInformation("Run {RunId}'s pause expired while the host was down; stopped.", record.RunId);
                }

                return;
            }

            // AB#849: a paused run whose journal does not verify can never resume on it.
            var journal = await TryReadJournalAsync(record.RunId, runUlid, ct).ConfigureAwait(false);
            if (journal is null)
            {
                // AB#888: a journal anchored to a legacy-unbound ledger fails for that reason; name it.
                var reason = await runStore.HasLegacyUnboundLedgerAsync(runUlid, ct).ConfigureAwait(false)
                    ? RunInterruption.LedgerLegacyUnboundReason
                    : RunInterruption.JournalFailedReason;
                runIndex.Fail(record.RunId, reason, RunStopReason.HostRestart, RunStatus.Paused);
                return;
            }

            var answered = journal.Any(e => e.StepNumber == pause.Step && string.Equals(e.Kind, IdeAnt.AskOwnerKind, StringComparison.Ordinal));

            // AB#754: as for any run re-driven at startup, a ledger that fails its chain check
            // is not continued; the run fails and the drain sends its notice.
            if (answered && await LedgerDistrustReasonAsync(record.RunId, runUlid, ct).ConfigureAwait(false) is { } distrust)
            {
                runIndex.Fail(record.RunId, distrust, RunStopReason.HostRestart, RunStatus.Paused);
                return;
            }

            if (answered)
            {
                // The binding first: a resume refused on a changed working tree tells the owner
                // in the run's topic, and the run then waits for the owner like any paused run.
                RestoreOrRebind(record, binding);
                var resume = await pauses.FinishInterruptedResumeAsync(record.RunId, ct).ConfigureAwait(false);
                if (resume.Status == RunResumeStatus.Resumed)
                {
                    resumed.Add(record.RunId);
                    logger.LogInformation("Paused run {RunId} had its answer journaled before the restart; re-enqueued to finish the resume.", record.RunId);
                }
                else
                {
                    logger.LogWarning("Paused run {RunId} had its answer journaled before the restart, but the resume was refused ({Status}).", record.RunId, resume.Status);
                }

                return;
            }

            if (binding is not null)
            {
                Restore(binding, record.Goal);
                logger.LogInformation("Restored the binding of paused run {RunId}; it waits for the owner's answer until {ExpiresAt}.", record.RunId, pause.ExpiresAt);
            }
        }

        // AB#838: Pending rows in creation order (the run id, a ULID, breaks a tie). Each
        // is either enqueued (and added to `resumed`, so the drain leaves it alone) or
        // failed, by its age alone. A row whose step throws stays Pending for the next start.
        //
        // ADR-0021 D3: the age runs from the row's last request for an executor — its latest
        // resume when it has one (RunRecord.QueuedAt) — and a row whose owner answer is in
        // its journal (a resumed pause) is re-enqueued whatever its age: that answer is never
        // thrown away as stale.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "One bad Pending row must not cost the rest of the pass or host startup.")]
        private async Task RequeuePendingRunsAsync(
            IReadOnlyList<RunRecord> records, Dictionary<string, RunBinding> awaitingNotice, HashSet<string> resumed, CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            var pending = records
                .Where(r => r.Status == RunStatus.Pending)
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.RunId, StringComparer.Ordinal);
            var requeued = 0;
            foreach (var record in pending)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (now - record.QueuedAt <= _pendingRequeueWindow || await HasJournaledAnswerAsync(record, ct).ConfigureAwait(false))
                    {
                        await RequeuePendingRunAsync(record, awaitingNotice.GetValueOrDefault(record.RunId), ct).ConfigureAwait(false);
                        resumed.Add(record.RunId);
                        requeued++;
                    }
                    else if (runIndex.Fail(record.RunId, RunInterruption.StalePendingReason, RunStopReason.HostRestart, RunStatus.Pending))
                    {
                        logger.LogWarning(
                            "Run {RunId} was still Pending from {QueuedAt}, older than the {Window} re-enqueue window; marked Failed ({Reason}).",
                            record.RunId, record.QueuedAt, _pendingRequeueWindow, RunInterruption.StalePendingReason);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Startup pass failed for Pending run {RunId}; it stays Pending.", record.RunId);
                }
            }

            if (requeued > 0)
            {
                logger.LogInformation("Startup resumption re-enqueued {Count} Pending run(s).", requeued);
            }
        }

        private async Task<bool> HasJournaledAnswerAsync(RunRecord record, CancellationToken ct)
        {
            if (!Ulid.TryParse(record.RunId, out var runUlid) || !runStore.HasJournal(runUlid))
            {
                return false;
            }

            // AB#849: an answer in a journal that does not verify is no answer.
            var journal = await TryReadJournalAsync(record.RunId, runUlid, ct).ConfigureAwait(false);
            return journal?.Any(e => string.Equals(e.Kind, IdeAnt.AskOwnerKind, StringComparison.Ordinal)) == true;
        }

        private async Task RequeuePendingRunAsync(RunRecord record, RunBinding binding, CancellationToken ct)
        {
            RestoreOrRebind(record, binding);
            if (await queue.TryRequeueAsync(record.RunId, ct).ConfigureAwait(false))
            {
                logger.LogInformation("Re-enqueued run {RunId}, still Pending from {CreatedAt}.", record.RunId, record.CreatedAt);
            }
        }

        private void RestoreOrRebind(RunRecord record, RunBinding binding)
        {
            if (binding is null)
            {
                RebindChannel(record);
            }
            else
            {
                Restore(binding, record.Goal);
            }
        }

        private void Restore(RunBinding binding, string goal)
        {
            channelMap.Set(binding.RunId, binding.ChannelId);
            if (binding.ThreadId is int threadId)
            {
                topicMap.Set(binding.RunId, binding.ChannelId, threadId);
            }

            completionNotifier.Register(binding.RunId, goal);
        }

        // Each notice is bounded by NoticeTimeout and the whole drain by NoticeDrainCap;
        // what is not delivered stays owed and the next start retries it.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "The drain runs detached from startup; a failure is logged and "
                + "the undelivered notices wait for the next start.")]
        private async Task DrainMissedNoticesAsync(IReadOnlyCollection<RunBinding> awaitingNotice, HashSet<string> resumed, CancellationToken stopping)
        {
            try
            {
                using var capped = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                capped.CancelAfter(NoticeDrainCap);
                var due = DueNotices(awaitingNotice, resumed);
                for (var i = 0; i < due.Count; i++)
                {
                    if (capped.IsCancellationRequested)
                    {
                        logger.LogWarning("Deferred {Count} missed completion notice(s) to the next start.", due.Count - i);
                        return;
                    }

                    await SendMissedNoticeAsync(due[i].Binding, due[i].Record, capped.Token).ConfigureAwait(false);
                }

                // ADR-0021 D3: then the pause notices Comms did not take before the restart.
                await pauses.SendOwedPauseNoticesAsync(capped.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Sending missed completion notices failed; the rest wait for the next start.");
            }
        }

        // Read after the close pass, so a run it just closed is announced with its final status.
        private List<(RunBinding Binding, RunRecord Record)> DueNotices(IReadOnlyCollection<RunBinding> awaitingNotice, HashSet<string> resumed)
        {
            var since = clock.GetUtcNow() - MissedNoticeLookback;
            var due = new List<(RunBinding Binding, RunRecord Record)>();
            foreach (var binding in awaitingNotice)
            {
                if (!resumed.Contains(binding.RunId)
                    && runIndex.Get(binding.RunId) is { CompletedAt: { } completedAt } record
                    && completedAt >= since)
                {
                    due.Add((binding, record));
                }
            }

            return due;
        }

        private async Task SendMissedNoticeAsync(RunBinding binding, RunRecord record, CancellationToken capped)
        {
            var (status, verdict) = RunInterruption.IsLive(record.Status, record.Error)
                ? (RunInterruption.NotResumableReason, null)
                : RunCompletionReport.For(record);
            Restore(binding, record.Goal);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(capped);
            bounded.CancelAfter(NoticeTimeout);
            try
            {
                await completionNotifier.NotifyCompletedAsync(binding.RunId, status, verdict, bounded.Token).ConfigureAwait(false);
                logger.LogInformation("Sent the missed completion notice of run {RunId} ({Status}).", binding.RunId, status);
            }
            catch (OperationCanceledException) when (bounded.IsCancellationRequested)
            {
                logger.LogWarning("The missed completion notice of run {RunId} was not delivered in time.", binding.RunId);
            }
        }

        private async Task<bool> TryResumeAsync(
            RunRecord record, RunBinding binding, List<(RunRecord Record, string Reason)> notResumed, CancellationToken ct)
        {
            if (!IsResumable(record))
            {
                AddIfRunning(notResumed, record, RunInterruption.NotResumableReason);
                return false;
            }

            // AB#754: re-verify the ledger's HMAC hash-chain before re-driving a
            // resumed run. A tamper (mismatch) means the durable execution truth was
            // altered while the host was down — flag it and DO NOT resume, rather than
            // continue a run on top of a corrupted ledger. Torn-final-line and legacy
            // null-chain ledgers verify clean (handled in RunStore). A ledger that cannot
            // be read at all (a corrupt line mid-file) is treated the same way.
            if (Ulid.TryParse(record.RunId, out var verifyRunId)
                && await LedgerDistrustReasonAsync(record.RunId, verifyRunId, ct).ConfigureAwait(false) is { } distrust)
            {
                AddIfRunning(notResumed, record, distrust);
                return false;
            }

            // AB#849: a run is re-driven only on a journal that verifies; replaying a forged or
            // pre-signing journal would hand the run results it never produced.
            if (Ulid.TryParse(record.RunId, out var journalRunId)
                && await TryReadJournalAsync(record.RunId, journalRunId, ct).ConfigureAwait(false) is null)
            {
                AddIfRunning(notResumed, record, RunInterruption.JournalFailedReason);
                return false;
            }

            // AB#882: counted before it is queued; past the cap a Running row is closed by the
            // close pass with the reason, an interrupted (Stopped) one is failed here.
            if (!runIndex.TryCountResume(record.RunId, _maxResumes))
            {
                if (record.Status == RunStatus.Running)
                {
                    notResumed.Add((record, RunInterruption.ResumeLimitReason(_maxResumes)));
                }
                else
                {
                    FailOverResumeLimit(record, RunStatus.Stopped);
                }

                return false;
            }

            // AB#729: RunChannelMap is in-memory and lost on restart, so a resumed
            // run would otherwise fall back to the single configured channel — the
            // human watching the project channel would never see its approval gate.
            // Re-bind the run to its project channel by reverse-mapping the PERSISTED
            // WorkingDir (the inverse of ResolveWorkingDir). No/ambiguous match =>
            // skip (Set ignores null), keeping the current single-channel fallback.
            // ADR-0021: a bound run gets its full binding back instead.
            RestoreOrRebind(record, binding);
            await queue.EnqueueAsync(record.RunId, ct).ConfigureAwait(false);
            logger.LogInformation(
                "Resuming interrupted run {RunId} (status {Status}); re-enqueued for journal replay.",
                record.RunId, record.Status);
            return true;
        }

        // The drain then sends the failed run's notice: it is not in `resumed` and now has an end time.
        private void FailOverResumeLimit(RunRecord record, RunStatus expected)
        {
            var reason = RunInterruption.ResumeLimitReason(_maxResumes);
            if (runIndex.Fail(record.RunId, reason, RunStopReason.HostRestart, expected))
            {
                logger.LogWarning(
                    "Run {RunId} was resumed {MaxResumes} times already; marked Failed instead of resuming it again ({Reason}).",
                    record.RunId, _maxResumes, reason);
            }
        }

        // Null when the ledger verifies; otherwise the reason the run fails with, logged here.
        private async Task<string> LedgerDistrustReasonAsync(string runId, Ulid runUlid, CancellationToken ct)
        {
            try
            {
                await runStore.ReadLedgerAsync(runUlid, ct).ConfigureAwait(false);
                return null;
            }
            catch (LedgerChainVerificationException ex) when (ex.LegacyUnbound)
            {
                logger.LogError(ex,
                    "Ledger of run {RunId} is signed in the legacy format, not bound to the run; refusing to resume it.", runId);
                return RunInterruption.LedgerLegacyUnboundReason;
            }
            catch (LedgerChainVerificationException ex)
            {
                logger.LogError(ex,
                    "Ledger chain verification failed for run {RunId}; refusing to resume a tampered run.", runId);
                return RunInterruption.LedgerFailedReason;
            }
            catch (Exception ex) when (IsLedgerUnverifiable(ex))
            {
                logger.LogError(ex, "Ledger of run {RunId} could not be read or verified; refusing to trust it.", runId);
                return RunInterruption.LedgerFailedReason;
            }
        }

        // AB#849: the verified journal, or null (logged) when it fails verification or cannot be
        // read or verified. Null is never read as "no journal": the caller does not resume.
        private async Task<IReadOnlyList<ActivityJournalEntry>> TryReadJournalAsync(string runId, Ulid runUlid, CancellationToken ct)
        {
            try
            {
                return await runStore.ReadJournalAsync(runUlid, ct).ConfigureAwait(false);
            }
            catch (JournalVerificationException ex)
            {
                logger.LogError(ex, "Journal verification failed for run {RunId}; refusing to replay it.", runId);
                return null;
            }
            catch (Exception ex) when (IsLedgerUnverifiable(ex))
            {
                logger.LogError(ex, "Journal of run {RunId} could not be read or verified; refusing to replay it.", runId);
                return null;
            }
        }

        // Unreadable (corrupt line, IO) or unverifiable: HmacLedgerChainSigner throws
        // InvalidOperationException when its key is not configured.
        internal static bool IsLedgerUnverifiable(Exception ex)
            => ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException;

        private static void AddIfRunning(List<(RunRecord Record, string Reason)> notResumed, RunRecord record, string reason)
        {
            if (record.Status == RunStatus.Running)
            {
                notResumed.Add((record, reason));
            }
        }

        // A run whose outcome.json was written before the kill DID finish: it is completed
        // from that outcome (the same status mapping as the executor's Complete) — but only
        // when its ledger backs it (see OutcomeIsBackedAsync). Every other run is Failed
        // with the reason the scan found. Both are conditioned on a live / Running row, so a
        // row anything else moved meanwhile is left as it is. The progress document gets
        // the terminal mark the executor would have written. One row's failure is logged
        // and the pass moves on.
        private async Task CloseNotResumedRunsAsync(List<(RunRecord Record, string Reason)> runs, CancellationToken ct)
        {
            if (runs.Count == 0)
            {
                return;
            }

            using var scope = scopeFactory.CreateScope();
            var phaseRecorder = scope.ServiceProvider.GetRequiredService<IRunPhaseRecorder>();
            foreach (var (record, reason) in runs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await CloseNotResumedRunAsync(record, reason, phaseRecorder, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Closing not-resumed run {RunId} failed; failing it with its reason.", record.RunId);
                    FailBestEffort(record.RunId, reason);
                }
            }
        }

        // Last resort after a close threw: the row must not stay Running undriven.
        private void FailBestEffort(string runId, string reason)
        {
            try
            {
                runIndex.Fail(runId, reason, RunStopReason.HostRestart, RunStatus.Running);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Run {RunId} could not be failed; it stays Running.", runId);
            }
        }

        private async Task CloseNotResumedRunAsync(RunRecord record, string reason, IRunPhaseRecorder phaseRecorder, CancellationToken ct)
        {
            var runId = record.RunId;
            var hasId = Ulid.TryParse(runId, out var runUlid);
            if (hasId && reason == RunInterruption.NotResumableReason && runStore.HasOutcome(runUlid))
            {
                var read = await runStore.TryReadOutcomeAsync(runUlid, ct).ConfigureAwait(false);
                if (read is null)
                {
                    logger.LogWarning(
                        "Run {RunId} has an outcome.json that is unreadable, oversized or not its own; not trusted.", runId);
                }
                else if (await OutcomeDistrustReasonAsync(record, runUlid, read, ct).ConfigureAwait(false) is { } distrust)
                {
                    reason = distrust;
                }
                else
                {
                    var outcome = read.Outcome;
                    if (runIndex.Complete(runId, outcome))
                    {
                        phaseRecorder.AppendIfRunStarted(runUlid, RunPhase.Finished);
                        logger.LogWarning(
                            "Run {RunId} was Running but had recorded its outcome; completed as {Result}.",
                            runId, outcome.Result);
                    }

                    return;
                }
            }

            if (!runIndex.Fail(runId, reason, RunStopReason.HostRestart, RunStatus.Running))
            {
                return;
            }

            if (hasId)
            {
                phaseRecorder.AppendIfRunStarted(runUlid, RunPhase.Failed);
            }

            logger.LogWarning(
                "Run {RunId} was Running with nothing to resume it; marked Failed ({Reason}).", runId, reason);
        }

        // A governed run's outcome — its steps are recorded in the HMAC-chained ledger — is
        // trusted only when that ledger verifies end to end: with a signer configured every
        // entry must be signed (the resume path's tolerance of unsigned legacy entries does
        // not apply here). An empty ledger can back a run that ended without a step, but
        // never a Success. A-prime keeps no ledger, so there is nothing to check. AB#832:
        // every run's outcome.json must also carry a signature that verifies; one written
        // before AB#832 does not. Null when the outcome may be trusted.
        private async Task<string> OutcomeDistrustReasonAsync(RunRecord record, Ulid runUlid, OutcomeReadResult read, CancellationToken ct)
        {
            var outcome = read.Outcome;
            if (record.Mode != RunMode.Governed)
            {
                return OutcomeSignatureDistrustReason(record, read);
            }

            IReadOnlyList<ExecutionLedgerEntry> entries;
            try
            {
                entries = await runStore.ReadLedgerAsync(runUlid, ct).ConfigureAwait(false);
            }
            catch (LedgerChainVerificationException ex)
            {
                logger.LogError(ex, "Ledger chain verification failed for run {RunId}; its outcome is not trusted.", record.RunId);
                return ex.LegacyUnbound ? RunInterruption.LedgerLegacyUnboundReason : RunInterruption.LedgerFailedReason;
            }
            catch (Exception ex) when (IsLedgerUnverifiable(ex))
            {
                logger.LogError(ex, "Ledger of run {RunId} could not be read or verified; its outcome is not trusted.", record.RunId);
                return RunInterruption.LedgerFailedReason;
            }

            if (runStore.HasLedgerSigner && entries.Any(e => e.EntryHmac is null))
            {
                logger.LogError("Ledger of run {RunId} has unsigned entries; its outcome is not trusted.", record.RunId);
                return RunInterruption.LedgerFailedReason;
            }

            // ADR-0022: the compiler's step-0 control-plane events are not steps; a Success
            // backed only by them is as unbacked as one with an empty ledger.
            if (ControlPlaneLedger.ExecutionSteps(entries).Count == 0 && outcome.Result == OutcomeResult.Success)
            {
                logger.LogError("Run {RunId} has a Success outcome but no ledger entries; the outcome is not trusted.", record.RunId);
                return RunInterruption.OutcomeUnbackedReason;
            }

            return OutcomeSignatureDistrustReason(record, read);
        }

        private string OutcomeSignatureDistrustReason(RunRecord record, OutcomeReadResult read)
        {
            if (read.Verified)
            {
                return null;
            }

            logger.LogError("Run {RunId} has an outcome.json whose signature is missing or does not verify; the outcome is not trusted.", record.RunId);
            return RunInterruption.OutcomeUnbackedReason;
        }

        // AB#729: re-bind a resumed run to its project channel by reverse-mapping its
        // persisted WorkingDir through ProjectChannels. Best-effort and quiet on a miss:
        // a run started in DefaultWorkingDir (or one whose dir maps to no/ambiguous
        // channel) has no project channel to restore and correctly keeps the single-
        // channel fallback.
        private void RebindChannel(RunRecord record)
        {
            // AB#744: prefer the channel persisted at Register — an exact restore that
            // beats the WorkingDir reverse-map in the dir-overlap edge case. Keep the
            // reverse-map as the fallback for pre-existing rows (null ChannelId).
            var fromPersisted = !string.IsNullOrEmpty(record.ChannelId);
            var channelId = fromPersisted
                ? record.ChannelId
                : _inboxOptions.ResolveChannelForWorkingDir(record.WorkingDir);
            if (string.IsNullOrEmpty(channelId))
            {
                return;
            }

            channelMap.Set(record.RunId, channelId);
            logger.LogInformation(
                "Re-bound resumed run {RunId} to channel '{ChannelId}' ({Source}, working dir {WorkingDir}).",
                record.RunId, channelId, fromPersisted ? "persisted" : "reverse-mapped", record.WorkingDir);
        }

        // A run is resumable only when the index says it was mid-flight AND the
        // on-disk run tree confirms it: a journal exists (it started) and no
        // outcome.json exists (it never reached an end). Both guards are required —
        // the index status alone can lie after a hard kill (Status stays Running),
        // and the disk alone cannot distinguish an owner-stop from an interruption.
        private bool IsResumable(RunRecord record)
        {
            var statusResumable = record.Status == RunStatus.Running
                || (record.Status == RunStatus.Stopped && record.Error == RunInterruption.InterruptedReason);
            if (!statusResumable)
            {
                return false;
            }

            if (!Ulid.TryParse(record.RunId, out var runId))
            {
                return false;
            }

            return runStore.HasJournal(runId) && !runStore.HasOutcome(runId);
        }
    }
}
