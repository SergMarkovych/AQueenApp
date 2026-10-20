using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AQueen.App.Data.Runs;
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
    // completed from its outcome.json when the run had recorded one its ledger backs,
    // else Failed / "Interrupted (not resumable)" (or "Ledger failed verification" when
    // the ledger is why): nothing will ever drive it again, so it must not read as
    // Running. Resume is decided first, so the two never disagree.
    // Pending rows are left alone: this pass neither re-enqueues nor closes them.
    //
    // ADR-0021 D1: before the scan, the channel / topic / owner-bound caches are rebuilt
    // from the bindings of every live run still owed its completion notice. After the
    // close pass, a bound run that ended within MissedNoticeLookback without its notice
    // (the host died first), or an interrupted run this pass did not resume, gets it now.
    public sealed class RunResumptionService(
        IRunIndex runIndex,
        RunStore runStore,
        RunQueue queue,
        IRunChannelMap channelMap,
        IRunTopicMap topicMap,
        IRunBindingStore bindingStore,
        IRunCompletionNotifier completionNotifier,
        IServiceScopeFactory scopeFactory,
        IOptions<InboxConsumerOptions> inboxOptions,
        TimeProvider clock,
        ILogger<RunResumptionService> logger) : IHostedService
    {
        internal static readonly TimeSpan MissedNoticeLookback = TimeSpan.FromHours(24);

        private readonly InboxConsumerOptions _inboxOptions = inboxOptions.Value;

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "Startup resumption is best-effort: a scan failure must not "
                + "prevent the host from starting and draining freshly submitted runs.")]
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                await ResumeInterruptedRunsAsync(cancellationToken).ConfigureAwait(false);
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

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private async Task ResumeInterruptedRunsAsync(CancellationToken ct)
        {
            var records = runIndex.GetAll();
            var awaitingNotice = RehydrateBindings(records);
            var resumed = new HashSet<string>(StringComparer.Ordinal);
            var notResumed = new List<(RunRecord Record, string Reason)>();
            foreach (var record in records)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    if (await TryResumeAsync(record, awaitingNotice.ContainsKey(record.RunId), notResumed, ct).ConfigureAwait(false))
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

            await CloseNotResumedRunsAsync(notResumed, ct).ConfigureAwait(false);
            await SendMissedCompletionNoticesAsync(awaitingNotice.Values, resumed, ct).ConfigureAwait(false);
        }

        // The bindings still owed a completion notice, by run id. Those of live runs are
        // restored into the caches so their controls, answers and notices route again.
        private Dictionary<string, RunBinding> RehydrateBindings(IReadOnlyList<RunRecord> records)
        {
            var byRun = records.ToDictionary(r => r.RunId, StringComparer.Ordinal);
            var awaiting = new Dictionary<string, RunBinding>(StringComparer.Ordinal);
            var restored = 0;
            foreach (var binding in bindingStore.GetAwaitingCompletionNotice())
            {
                if (!byRun.TryGetValue(binding.RunId, out var record))
                {
                    continue;
                }

                awaiting[binding.RunId] = binding;
                if (RunInterruption.IsLive(record.Status, record.Error))
                {
                    Restore(binding, record.Goal);
                    restored++;
                }
            }

            if (restored > 0)
            {
                logger.LogInformation("Restored the channel binding of {Count} live run(s).", restored);
            }

            return awaiting;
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

        // Read after the close pass, so a run it just closed is announced with its final
        // status. A notice that times out is logged and the rest still go out.
        private async Task SendMissedCompletionNoticesAsync(IEnumerable<RunBinding> awaiting, HashSet<string> resumed, CancellationToken ct)
        {
            var since = clock.GetUtcNow() - MissedNoticeLookback;
            foreach (var binding in awaiting)
            {
                ct.ThrowIfCancellationRequested();
                if (resumed.Contains(binding.RunId)
                    || runIndex.Get(binding.RunId) is not { CompletedAt: { } completedAt } record
                    || completedAt < since)
                {
                    continue;
                }

                var (status, verdict) = RunInterruption.IsLive(record.Status, record.Error)
                    ? (RunInterruption.NotResumableReason, null)
                    : RunCompletionReport.For(record);
                Restore(binding, record.Goal);
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bounded.CancelAfter(RunChannelBinder.CommsCallTimeout);
                try
                {
                    await completionNotifier.NotifyCompletedAsync(binding.RunId, status, verdict, bounded.Token).ConfigureAwait(false);
                    logger.LogInformation("Sent the missed completion notice of run {RunId} ({Status}).", binding.RunId, status);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("The missed completion notice of run {RunId} timed out.", binding.RunId);
                }
            }
        }

        private async Task<bool> TryResumeAsync(
            RunRecord record, bool bound, List<(RunRecord Record, string Reason)> notResumed, CancellationToken ct)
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
                && !await LedgerVerifiesAsync(record.RunId, verifyRunId, ct).ConfigureAwait(false))
            {
                AddIfRunning(notResumed, record, RunInterruption.LedgerFailedReason);
                return false;
            }

            // AB#729: RunChannelMap is in-memory and lost on restart, so a resumed
            // run would otherwise fall back to the single configured channel — the
            // human watching the project channel would never see its approval gate.
            // Re-bind the run to its project channel by reverse-mapping the PERSISTED
            // WorkingDir (the inverse of ResolveWorkingDir). No/ambiguous match =>
            // skip (Set ignores null), keeping the current single-channel fallback.
            // ADR-0021: a bound run's channel was already restored from its binding.
            if (!bound)
            {
                RebindChannel(record);
            }

            await queue.EnqueueAsync(record.RunId, ct).ConfigureAwait(false);
            logger.LogInformation(
                "Resuming interrupted run {RunId} (status {Status}); re-enqueued for journal replay.",
                record.RunId, record.Status);
            return true;
        }

        // False when the ledger fails its chain check or cannot be read; logged here.
        private async Task<bool> LedgerVerifiesAsync(string runId, Ulid runUlid, CancellationToken ct)
        {
            try
            {
                await runStore.ReadLedgerAsync(runUlid, ct).ConfigureAwait(false);
                return true;
            }
            catch (LedgerChainVerificationException ex)
            {
                logger.LogError(ex,
                    "Ledger chain verification failed for run {RunId}; refusing to resume a tampered run.", runId);
                return false;
            }
            catch (Exception ex) when (IsLedgerUnverifiable(ex))
            {
                logger.LogError(ex, "Ledger of run {RunId} could not be read or verified; refusing to trust it.", runId);
                return false;
            }
        }

        // Unreadable (corrupt line, IO) or unverifiable: HmacLedgerChainSigner throws
        // InvalidOperationException when its key is not configured.
        private static bool IsLedgerUnverifiable(Exception ex)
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
                runIndex.Fail(runId, reason, RunStatus.Running);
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
                var outcome = runStore.TryReadOutcome(runUlid);
                if (outcome is null)
                {
                    logger.LogWarning(
                        "Run {RunId} has an outcome.json that is unreadable, oversized or not its own; not trusted.", runId);
                }
                else if (await OutcomeDistrustReasonAsync(record, runUlid, outcome, ct).ConfigureAwait(false) is { } distrust)
                {
                    reason = distrust;
                }
                else
                {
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

            if (!runIndex.Fail(runId, reason, RunStatus.Running))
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

        // outcome.json is not signed (AB#832), so a governed run's outcome — its steps are
        // recorded in the HMAC-chained ledger — is trusted only when that ledger verifies
        // end to end: with a signer configured every entry must be signed (the resume
        // path's tolerance of unsigned legacy entries does not apply here). An empty ledger
        // can back a run that ended without a step, but never a Success. A-prime keeps no
        // ledger, so there is nothing to check. Null when the outcome may be trusted.
        private async Task<string> OutcomeDistrustReasonAsync(RunRecord record, Ulid runUlid, Outcome outcome, CancellationToken ct)
        {
            if (record.Mode != RunMode.Governed)
            {
                return null;
            }

            IReadOnlyList<ExecutionLedgerEntry> entries;
            try
            {
                entries = await runStore.ReadLedgerAsync(runUlid, ct).ConfigureAwait(false);
            }
            catch (LedgerChainVerificationException ex)
            {
                logger.LogError(ex, "Ledger chain verification failed for run {RunId}; its outcome is not trusted.", record.RunId);
                return RunInterruption.LedgerFailedReason;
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

            if (entries.Count == 0 && outcome.Result == OutcomeResult.Success)
            {
                logger.LogError("Run {RunId} has a Success outcome but no ledger entries; the outcome is not trusted.", record.RunId);
                return RunInterruption.OutcomeUnbackedReason;
            }

            return null;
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
