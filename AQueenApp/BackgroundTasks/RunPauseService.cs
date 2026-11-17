using System.Runtime.InteropServices;
using System.Text.Json;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Messages;
using AQueen.Types.Configurations;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.BackgroundTasks
{
    public enum RunResumeStatus
    {
        Resumed,
        NotPaused,
        Expired,
        WorkingTreeChanged,
        AlreadyAnswered,
        LedgerFailed,
        JournalFailed,

        // AB#882: restarts already resumed the run RunResumption:MaxResumes times; it failed instead.
        ResumeLimitReached,
    }

    // Message is the owner-facing reason when the run did not resume.
    public readonly record struct RunResumeResult(RunResumeStatus Status, string Message);

    // AB#887: the executor's check of a resumed run right before its claim. Refusal is null
    // when the run may be claimed. Repaused is whether the refusal put the run back to Paused;
    // false with a refusal means it was no longer a resumed Pending run (it turned final).
    [StructLayout(LayoutKind.Auto)]
    public readonly record struct RunStartCheck(RunResumeResult? Refusal, bool Repaused);

    // ADR-0021 D3: the Paused lifecycle. A run whose owner question timed out is paused,
    // not ended; the owner's answer, written into the run's journal as the paused step's
    // ask_owner activity, resumes it, so the replay continues past the question without
    // parking the serial executor. A pause expires after its project's TTL (default 7
    // days) and the run stops.
    public interface IRunPauseService
    {
        // Running -> Paused, with the working-tree fingerprint and expiry; the owner is
        // told in the run's topic. False when the run was no longer Running.
        Task<bool> PauseAsync(string runId, int step, string question, CancellationToken ct);

        bool IsPaused(string runId);

        // Expiry, then the working tree, then the ledger chain are checked; then the answer
        // is journaled (the commit point), the run goes back to Pending and is enqueued.
        Task<RunResumeResult> ResumeAsync(string runId, string answer, CancellationToken ct);

        // The owner stopped a Paused run: Stopped, completion notice, topic closed. False
        // when the run was not Paused.
        Task<bool> StopAsync(string runId, CancellationToken ct);

        // Stops every Paused run past its expiry, with its completion notice. Returns how many.
        Task<int> ExpireDueAsync(CancellationToken ct);

        // Startup: a Paused run whose answer is already journaled (the host died between the
        // resume's journal write and its status write). The working tree is checked again as
        // on any resume; a refusal keeps the run Paused and tells the owner in its topic.
        Task<RunResumeResult> FinishInterruptedResumeAsync(string runId, CancellationToken ct);

        // AB#887: the executor, right before it claims a resumed run (one Pending with a kept
        // pause, RunRecord.ResumedPause). The run waited in the serial queue, or across a
        // restart, after its resume was checked, so the working tree is checked again as on
        // any resume, and build output is cleared again. A refusal puts the run back to Paused
        // (its journaled answer stays) and tells the owner in its topic, as a startup refusal
        // does. No refusal when the run may be claimed, or is no longer a resumed Pending run
        // (the claim then decides); otherwise the refusal, and the run is not to be claimed.
        Task<RunStartCheck> CheckBeforeStartAsync(string runId, CancellationToken ct);

        // A pause notice Comms did not take is owed (the binding's PauseNotifiedAt is older
        // than the pause, or unset). Sends each owed one, records it, and returns how many
        // went out. Run by the startup notice drain and the periodic sweeper.
        Task<int> SendOwedPauseNoticesAsync(CancellationToken ct);
    }

    // Singleton: one gate serializes every pause transition in this process, so two answers
    // (Telegram and the web UI) can never both journal an answer for the same question, and
    // a stop or expiry never interleaves with a resume. Every write is also a
    // compare-and-swap on the index, as all run transitions are (AB#827).
    //
    // The re-enqueue goes through RunQueue.EnqueueAsync, never TryRequeueAsync: that one
    // refuses a run id this process queued before, and a run that pauses, resumes and
    // pauses again in one boot must be queued every time it resumes.
    //
    // AB#882: a resume after a host restart (FinishInterruptedResumeAsync, run by the startup
    // scan) is counted in the run index before the run is queued; one past
    // RunResumption:MaxResumes fails the run instead (RunResumeStatus.ResumeLimitReached). An
    // owner's live answer is not counted: run code cannot produce one, each needs the owner.
    public sealed class RunPauseService(
        IRunIndex runIndex,
        RunStore runStore,
        RunQueue queue,
        IProjectStore projectStore,
        IWorkingTreeFingerprint fingerprint,
        IRunCompletionNotifier notifier,
        IRunBindingStore bindingStore,
        TimeProvider clock,
        IOptions<RunResumptionOptions> resumptionOptions,
        ILogger<RunPauseService> logger,
        IProcessLauncher launcher = null) : IRunPauseService, IDisposable
    {
        private readonly IProcessLauncher _launcher = launcher ?? ProcessLauncher.Shared;

        private readonly int _maxResumes = resumptionOptions.Value.MaxResumes;

        internal const int MaxQuestionLength = 4000;

        private static readonly StringComparison PathComparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static readonly string CapText =
            $"more than {WorkingTreeFingerprint.DefaultMaxFiles:N0} files or {WorkingTreeFingerprint.DefaultMaxBytes / (1024 * 1024 * 1024)} GB of content, build output not counted";

        // The pause notice and every resume reply of a run paused without a fingerprint. The
        // cause is not stored with the pause, so a later reply names every one it can be;
        // AB#879: the pause notice names the cause when the fingerprint gave one.
        internal static readonly string NotResumableText =
            $"cannot be resumed: its working tree could not be verified when it paused (too large: {CapText}; unreadable; "
                + "or a link or git config leading outside the checked files). Stop the run and start it again.";

        internal static string NotResumableBecause(string reason) => $"cannot be resumed: {reason}. Stop the run and start it again.";

        private readonly SemaphoreSlim _gate = new(1, 1);

        // The drain and the sweeper never send the same owed notice twice at once.
        private readonly SemaphoreSlim _noticeGate = new(1, 1);

        public async Task<bool> PauseAsync(string runId, int step, string question, CancellationToken ct)
        {
            var record = runIndex.Get(runId);
            if (record is null)
            {
                return false;
            }

            var now = clock.GetUtcNow();
            var (tree, refusal) = await fingerprint.ComputeWithReasonAsync(record.WorkingDir, ct).ConfigureAwait(false);
            var pause = new RunPause(step, Bounded(question), now, now + TtlFor(record), tree);
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!runIndex.MarkPaused(runId, pause))
                {
                    return false;
                }
            }
            finally
            {
                _gate.Release();
            }

            if (tree is null)
            {
                logger.LogWarning("Run {RunId} paused without a working-tree fingerprint; it cannot be resumed.", runId);
            }

            logger.LogInformation("Run {RunId} paused at step {Step} until {ExpiresAt}.", runId, step, pause.ExpiresAt);
            await SendPauseNoticeAsync(runId, pause, refusal, ct).ConfigureAwait(false);
            return true;
        }

        public bool IsPaused(string runId)
            => !string.IsNullOrWhiteSpace(runId) && runIndex.Get(runId)?.Status == RunStatus.Paused;

        public async Task<RunResumeResult> ResumeAsync(string runId, string answer, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await ResumeLockedAsync(runId, answer, ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> StopAsync(string runId, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!runIndex.MarkStopped(runId, RunInterruption.StoppedReason, RunStatus.Paused))
                {
                    return false;
                }
            }
            finally
            {
                _gate.Release();
            }

            logger.LogInformation("Paused run {RunId} stopped by the owner.", runId);
            await notifier.NotifyCompletedAsync(runId, RunInterruption.StoppedReason, verdict: null, ct).ConfigureAwait(false);
            return true;
        }

        public async Task<int> ExpireDueAsync(CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            var expired = 0;
            foreach (var record in runIndex.GetAll())
            {
                ct.ThrowIfCancellationRequested();
                if (record is { Status: RunStatus.Paused, Pause: { } pause } && pause.IsExpired(now)
                    && await ExpireAsync(record.RunId, pause, ct).ConfigureAwait(false))
                {
                    expired++;
                }
            }

            return expired;
        }

        public async Task<RunResumeResult> FinishInterruptedResumeAsync(string runId, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (runIndex.Get(runId) is not { Status: RunStatus.Paused, Pause: { } pause } record)
                {
                    return new RunResumeResult(RunResumeStatus.NotPaused, $"run {runId} is not paused.");
                }

                if (await TreeRefusalAsync(runId, record, pause, ct).ConfigureAwait(false) is { } refused)
                {
                    await notifier.NotifyOwnerAsync(runId, refused.Message, ct).ConfigureAwait(false);
                    return refused;
                }

                // A restart: counted (a Paused row does not show whether it was a crash or a
                // graceful stop). The scan's notice drain tells the owner of a run failed here.
                return await CommitResumeAsync(runId, countsAsRestart: true).ConfigureAwait(false)
                    ? new RunResumeResult(RunResumeStatus.Resumed, $"Resuming run {RunText.ShortId(runId)} with your answer.")
                    : ResumeLimitResult(runId);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<RunStartCheck> CheckBeforeStartAsync(string runId, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (runIndex.Get(runId) is not { Status: RunStatus.Pending, ResumedPause: { } pause } record)
                {
                    return default;
                }

                if (await TreeRefusalAsync(runId, record, pause, ct).ConfigureAwait(false) is not { } refused)
                {
                    return default;
                }

                // The swap's own result, not a later read: once the gate is released, an answer
                // can move the run back to Pending and queue it again.
                var repaused = runIndex.ReturnToPaused(runId);
                if (repaused)
                {
                    logger.LogWarning("Resumed run {RunId} not started: it is Paused again ({Reason}).", runId, refused.Status);
                    await notifier.NotifyOwnerAsync(runId, refused.Message, ct).ConfigureAwait(false);
                }

                return new RunStartCheck(refused, repaused);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<int> SendOwedPauseNoticesAsync(CancellationToken ct)
        {
            await _noticeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var now = clock.GetUtcNow();
                var sent = 0;
                foreach (var record in runIndex.GetAll())
                {
                    ct.ThrowIfCancellationRequested();
                    if (record is { Status: RunStatus.Paused, Pause: { } pause } && !pause.IsExpired(now)
                        && bindingStore.Get(record.RunId) is { } binding
                        && (binding.PauseNotifiedAt is not { } notifiedAt || notifiedAt < pause.PausedAt)
                        && await SendPauseNoticeAsync(record.RunId, pause, notResumableReason: null, ct).ConfigureAwait(false))
                    {
                        logger.LogInformation("Sent the owed pause notice of run {RunId}.", record.RunId);
                        sent++;
                    }
                }

                return sent;
            }
            finally
            {
                _noticeGate.Release();
            }
        }

        public void Dispose()
        {
            _gate.Dispose();
            _noticeGate.Dispose();
        }

        private async Task<bool> SendPauseNoticeAsync(string runId, RunPause pause, string notResumableReason, CancellationToken ct)
        {
            if (!await notifier.NotifyPausedAsync(runId, pause.Question, pause.ExpiresAt, resumable: pause.Fingerprint is not null, notResumableReason, ct).ConfigureAwait(false))
            {
                return false;
            }

            bindingStore.MarkPauseNotified(runId);
            return true;
        }

        private async Task<RunResumeResult> ResumeLockedAsync(string runId, string answer, CancellationToken ct)
        {
            var record = runIndex.Get(runId);
            if (record is not { Status: RunStatus.Paused, Pause: { } pause } || !Ulid.TryParse(runId, out var runUlid))
            {
                return new RunResumeResult(RunResumeStatus.NotPaused, $"run {runId} is not paused.");
            }

            var shortId = RunText.ShortId(runId);
            if (pause.IsExpired(clock.GetUtcNow()))
            {
                await ExpireLockedAsync(runId, pause, ct).ConfigureAwait(false);
                return new RunResumeResult(RunResumeStatus.Expired, $"Run {shortId}'s pause expired at {Utc(pause.ExpiresAt)}; it has stopped.");
            }

            if (await TreeRefusalAsync(runId, record, pause, ct).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            if (await LedgerDistrustReasonAsync(runId, runUlid, ct).ConfigureAwait(false) is { } distrust)
            {
                if (runIndex.Fail(runId, distrust, RunStatus.Paused))
                {
                    await notifier.NotifyCompletedAsync(runId, nameof(RunStatus.Failed), distrust, ct).ConfigureAwait(false);
                }

                return new RunResumeResult(
                    RunResumeStatus.LedgerFailed,
                    string.Equals(distrust, RunInterruption.LedgerLegacyUnboundReason, StringComparison.Ordinal)
                        ? $"Run {shortId} cannot resume: its ledger was signed before run binding (legacy-unbound), so it is not trusted."
                        : $"Run {shortId} cannot resume: its ledger failed verification.");
            }

            // AB#849: the answer is written into a journal only when that journal verifies.
            var journal = await TryReadJournalAsync(runId, runUlid, ct).ConfigureAwait(false);
            if (journal is null)
            {
                if (runIndex.Fail(runId, RunInterruption.JournalFailedReason, RunStatus.Paused))
                {
                    await notifier.NotifyCompletedAsync(runId, nameof(RunStatus.Failed), RunInterruption.JournalFailedReason, ct).ConfigureAwait(false);
                }

                return new RunResumeResult(RunResumeStatus.JournalFailed, $"Run {shortId} cannot resume: its journal failed verification.");
            }

            if (journal.Any(e => e.StepNumber == pause.Step && string.Equals(e.Kind, IdeAnt.AskOwnerKind, StringComparison.Ordinal)))
            {
                // An earlier resume journaled its answer and never reached the status write (or
                // the startup scan refused it on a changed tree). The journaled answer stands;
                // this one is not written. Finish that resume, past the same checks.
                // Reached only from a live answer (ResumeAsync), never the startup scan: not counted.
                await CommitResumeAsync(runId, countsAsRestart: false).ConfigureAwait(false);
                return new RunResumeResult(RunResumeStatus.AlreadyAnswered, $"Run {shortId} already has an answer to this question; it resumes with that one.");
            }

            // The commit point: once the answer is in the journal it is the answer, and a crash
            // before the status write is finished by the startup scan (RunResumptionService).
            await runStore
                .AppendActivityAsync(
                    new ActivityJournalEntry(runUlid, pause.Step, IdeAnt.AskOwnerKind, JsonSerializer.Serialize(answer, AQueenJson.Options), clock.GetUtcNow()),
                    ct)
                .ConfigureAwait(false);
            await CommitResumeAsync(runId, countsAsRestart: false).ConfigureAwait(false);
            logger.LogInformation("Paused run {RunId} resumed with the owner's answer to step {Step}.", runId, pause.Step);
            return new RunResumeResult(RunResumeStatus.Resumed, $"Resuming run {shortId} with your answer.");
        }

        // Owner decision 2: a resume is refused when the working tree changed since the pause,
        // or when that cannot be shown (no fingerprint then or now). Null when it may resume.
        private async Task<RunResumeResult?> TreeRefusalAsync(string runId, RunRecord record, RunPause pause, CancellationToken ct)
        {
            var shortId = RunText.ShortId(runId);
            // No fingerprint at the pause: nothing can ever show the tree unchanged, so no
            // answer will resume the run; say so instead of inviting another answer.
            if (pause.Fingerprint is null)
            {
                logger.LogWarning("Run {RunId} not resumed: its working tree {WorkingDir} had no fingerprint at the pause.", runId, record.WorkingDir);
                return new RunResumeResult(RunResumeStatus.WorkingTreeChanged, $"Run {shortId} {NotResumableText}");
            }

            var (tree, refusal) = await fingerprint.ComputeWithReasonAsync(record.WorkingDir, ct).ConfigureAwait(false);
            if (tree is null)
            {
                logger.LogWarning("Run {RunId} not resumed: the working tree {WorkingDir} could not be fingerprinted now.", runId, record.WorkingDir);
                return new RunResumeResult(
                    RunResumeStatus.WorkingTreeChanged,
                    refusal is not null
                        ? $"Run {shortId} cannot resume now: {refusal}, so it cannot be shown to be unchanged since the pause. Fix that and answer again, or stop the run."
                        : $"Run {shortId} cannot resume now: its working tree could not be verified (unreadable, or too large to verify: {CapText}), "
                        + "so it cannot be shown to be unchanged since the pause. Shrink the working tree and answer again, or stop the run.");
            }

            if (!string.Equals(pause.Fingerprint, tree, StringComparison.Ordinal))
            {
                logger.LogWarning("Run {RunId} not resumed: its working tree {WorkingDir} changed since the pause.", runId, record.WorkingDir);
                return new RunResumeResult(
                    RunResumeStatus.WorkingTreeChanged,
                    $"Run {shortId} cannot resume: its working tree changed while it was paused (edited, new or removed files, gitignored ones included, or a commit or branch move; build output is not checked), "
                        + "so it would continue on files it has not seen. Restore the tree and answer again, or stop the run.");
            }

            return await BuildOutputRefusalAsync(runId, record, ct).ConfigureAwait(false);
        }

        // AB#879: build output survives a no-op or incremental build and the fingerprint does
        // not hash it, so once the tree matches, every bin/ and obj/ under the working dir is
        // deleted before the run is queued to build anything (links removed, never followed).
        // A delete that fails refuses the resume and the run stays paused: it never continues
        // on part-cleared output. A drive root or the temp directory is never a project folder
        // to clear. AB#887: a bin/ or obj/ holding a file git tracks refuses before anything is
        // deleted. Null when cleared.
        private async Task<RunResumeResult?> BuildOutputRefusalAsync(string runId, RunRecord record, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(record.WorkingDir))
            {
                return null;
            }

            var shortId = RunText.ShortId(runId);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(record.WorkingDir));
            if (!IsSharedRoot(root) && await BuildOutputPurge.TrackedOutputRefusalAsync(_launcher, root, ct).ConfigureAwait(false) is { } tracked)
            {
                logger.LogWarning("Run {RunId} not resumed: build output under {WorkingDir} cannot be cleared safely ({Reason}).", runId, root, tracked);
                return new RunResumeResult(RunResumeStatus.WorkingTreeChanged, $"Run {shortId} cannot resume: {tracked}.");
            }

            var failure = IsSharedRoot(root)
                ? new BuildOutputPurge.Failure(root, "a drive root or the temp directory, not a project folder", Listing: false)
                : BuildOutputPurge.Purge(root, BuildOutputPurge.Everything).FirstOrDefault();
            if (failure.RelativePath is null)
            {
                return null;
            }

            logger.LogWarning("Run {RunId} not resumed: build output under {WorkingDir} could not be cleared ({Path}: {Error}).", runId, root, failure.RelativePath, failure.Message);
            return new RunResumeResult(
                RunResumeStatus.WorkingTreeChanged,
                $"Run {shortId} cannot resume: build output could not be cleared ({failure.RelativePath}: {failure.Message}); resume refused. "
                    + "Close whatever holds it and answer again, or stop the run.");
        }

        private static bool IsSharedRoot(string root)
            => string.Equals(root, Path.TrimEndingDirectorySeparator(Path.GetPathRoot(root) ?? root), PathComparison)
                || string.Equals(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), PathComparison);

        // Past the commit point, so not cancellable: Paused -> Pending, then onto the queue.
        // AB#882: a resume after a restart is counted first; past the cap the run fails (false)
        // and is never queued.
        private async Task<bool> CommitResumeAsync(string runId, bool countsAsRestart)
        {
            if (countsAsRestart && !runIndex.TryCountResume(runId, _maxResumes))
            {
                if (runIndex.Fail(runId, RunInterruption.ResumeLimitReason(_maxResumes), RunStatus.Paused))
                {
                    logger.LogWarning("Paused run {RunId} was restarted {MaxResumes} times already; marked Failed instead of resuming it again.", runId, _maxResumes);
                }

                return false;
            }

            if (runIndex.ResumePaused(runId))
            {
                await queue.EnqueueAsync(runId, CancellationToken.None).ConfigureAwait(false);
            }

            return true;
        }

        private RunResumeResult ResumeLimitResult(string runId)
            => new(
                RunResumeStatus.ResumeLimitReached,
                $"Run {RunText.ShortId(runId)} cannot resume: it was restarted too many times ({_maxResumes}); it was stopped to protect the budget.");

        private async Task<bool> ExpireAsync(string runId, RunPause pause, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await ExpireLockedAsync(runId, pause, ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<bool> ExpireLockedAsync(string runId, RunPause pause, CancellationToken ct)
        {
            if (!runIndex.MarkStopped(runId, RunInterruption.PauseExpiredReason, RunStatus.Paused))
            {
                return false;
            }

            logger.LogInformation("Run {RunId}'s pause expired at {ExpiresAt}; stopped.", runId, pause.ExpiresAt);
            await notifier
                .NotifyCompletedAsync(runId, RunInterruption.PauseExpiredReason, $"no answer before {Utc(pause.ExpiresAt)} UTC", ct)
                .ConfigureAwait(false);
            return true;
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
                logger.LogError(ex, "Ledger of paused run {RunId} is signed in the legacy format, not bound to the run; refusing to resume it.", runId);
                return RunInterruption.LedgerLegacyUnboundReason;
            }
            catch (LedgerChainVerificationException ex)
            {
                logger.LogError(ex, "Ledger chain verification failed for paused run {RunId}; refusing to resume it.", runId);
                return RunInterruption.LedgerFailedReason;
            }
            catch (Exception ex) when (RunResumptionService.IsLedgerUnverifiable(ex))
            {
                logger.LogError(ex, "Ledger of paused run {RunId} could not be read or verified; refusing to resume it.", runId);
                return RunInterruption.LedgerFailedReason;
            }
        }

        private async Task<IReadOnlyList<ActivityJournalEntry>> TryReadJournalAsync(string runId, Ulid runUlid, CancellationToken ct)
        {
            try
            {
                return await runStore.ReadJournalAsync(runUlid, ct).ConfigureAwait(false);
            }
            catch (JournalVerificationException ex)
            {
                logger.LogError(ex, "Journal verification failed for paused run {RunId}; refusing to resume it.", runId);
                return null;
            }
            catch (Exception ex) when (RunResumptionService.IsLedgerUnverifiable(ex))
            {
                logger.LogError(ex, "Journal of paused run {RunId} could not be read or verified; refusing to resume it.", runId);
                return null;
            }
        }

        // A run registered for a project takes the project's TTL; any other run the default.
        private TimeSpan TtlFor(RunRecord record)
        {
            var days = record.ProjectId is null ? null : projectStore.Get(record.ProjectId)?.PauseTtlDays;
            return days is int d and > 0 ? TimeSpan.FromDays(d) : RunPause.DefaultTtl;
        }

        private static string Bounded(string question)
        {
            var text = question ?? string.Empty;
            return text.Length <= MaxQuestionLength ? text : text[..MaxQuestionLength];
        }

        private static string Utc(DateTimeOffset at)
            => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }
}
