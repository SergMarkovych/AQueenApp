using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using AQueen.App.Business.Run;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Types.Ids;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // Drains RunQueue and executes each run off the request thread, so
    // POST /api/runs can return 202 immediately. One run at a time at v1
    // (SingleReader queue) — concurrency is a later tuning concern.
    //
    // AB#577: not sealed so the drive seam (DriveRunAsync) is overridable in tests
    // that must hold a drive in-flight to exercise the duplicate-drive guard.
    public class RunExecutionService(
        RunQueue queue,
        IServiceScopeFactory scopeFactory,
        IRunIndex runIndex,
        IRunCancellationRegistry cancellation,
        IRunModeDispatcher dispatcher,
        IWorkingDirPolicy workingDirPolicy,
        ILogger<RunExecutionService> logger) : BackgroundService
    {
        // AB#577: in-process re-drive guard. The resumption scan and a normal
        // dequeue both funnel into ExecuteRunAsync, and after a hard kill the
        // EF-backed index keeps a run at Running with a journal + no outcome —
        // the SAME on-disk signature whether it was interrupted or is genuinely
        // still in-flight. So a restart / overlapping resumption can present an
        // already-executing runId for a second concurrent drive, which is
        // undefined (journal replay makes ACTIONS idempotent, not two passes).
        // TryAdd before driving / Remove in finally guarantees one drive per
        // runId IN THIS PROCESS. Cross-instance overlap (two hosts) is NOT
        // covered — that needs a persistent lease/CAS on the index and is a
        // documented follow-up, out of scope for AB#577.
        private readonly ConcurrentDictionary<string, byte> _inflight = new();

        // ADR-0021 D3: the pause transition (fingerprint, status write, owner notice) gets
        // this long even when the host is stopping.
        internal static readonly TimeSpan PauseTimeout = TimeSpan.FromMinutes(1);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var runId in queue.DequeueAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await ExecuteRunAsync(runId, stoppingToken).ConfigureAwait(false);
            }
        }

        internal async Task ExecuteRunAsync(string runId, CancellationToken stoppingToken)
        {
            var record = runIndex.Get(runId);
            if (record is null)
            {
                logger.LogWarning("Dequeued run {RunId} has no index record; skipping.", runId);
                return;
            }

            // AB#577: claim the runId before driving. A false TryAdd means this run
            // is already being driven in THIS process (a resumption re-enqueue of a
            // still-executing run, or an overlapping pass) — skip the duplicate drive.
            if (!_inflight.TryAdd(runId, 0))
            {
                logger.LogWarning("Run {RunId} already executing; skipping duplicate drive.", runId);
                return;
            }

            try
            {
                await DriveRunAsync(runId, record, stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                _inflight.TryRemove(runId, out _);
            }
        }

        // The actual Queen-backed drive of one run. AB#577: virtual so a test can
        // substitute a controllable/blocking fake drive to prove the in-flight
        // guard funnels two presentations of one runId into exactly one drive.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A background worker must not terminate because one run threw; "
                + "the failure is recorded against the run and the loop continues.")]
        internal virtual async Task DriveRunAsync(string runId, RunRecord record, CancellationToken stoppingToken)
        {
            // AB#809: re-check the allowed roots before every drive. A run resumed after a
            // restart (RunResumptionService) never passes RunFacade again, and the roots
            // may have changed since it was registered. Refused before MarkRunning and
            // before a cancellation token is registered. Failed is persisted BEFORE
            // Unregister (the AB#810 order), so a cancel-while-queued tombstone is dropped
            // and a late Cancel sees the terminal status. A missing dir is left to the
            // dispatch, as before. AB#820: a dir that overlaps the runs root is refused the
            // same way, guard on or off.
            var refusal = workingDirPolicy.Evaluate(record.WorkingDir) == WorkingDirVerdict.OutsideRoots
                ? workingDirPolicy.OutsideRootsMessage(record.WorkingDir)
                : workingDirPolicy.RunsRootRefusal(record.WorkingDir)?.Message;
            if (refusal is not null)
            {
                logger.LogWarning("Run {RunId} not driven: {Reason}", runId, LogText.Escape(refusal));
                var failed = runIndex.Fail(runId, refusal);
                cancellation.Unregister(runId);
                if (failed)
                {
                    await NotifyOwnerOfFailureAsync(runId, refusal, stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    await SkipFinishedRunAsync(runId).ConfigureAwait(false);
                }

                return;
            }

            // AB#887: a resumed run waited in this queue (behind a run whose code could write
            // its tree) or across a restart after its resume was checked, so it is checked
            // again here, the last step before the claim. Before Register: a host shutdown
            // during the check leaves it Pending with its pause for the next start to check,
            // where the cancellation catch below would end it Interrupted without one.
            if (record.ResumedPause is not null && await HeldBeforeStartAsync(runId, stoppingToken).ConfigureAwait(false))
            {
                return;
            }

            // AB#502: register a per-run token linked to the host token so /control
            // stop can cancel THIS run by id without tearing down the host. The queen
            // gets the linked token, not the raw host token.
            //
            // AB#827/#828: registered BEFORE the claim below, so a run the index shows
            // Running is always either registered here or not being driven at all —
            // RunFacade relies on that to stop an undriven run directly.
            var runToken = cancellation.Register(runId, stoppingToken);

            try
            {
                // AB#827: the claim is a compare-and-swap on a live status. A run stopped
                // while it waited in the queue (or finished by anyone else) is not driven.
                if (!runIndex.MarkRunning(runId))
                {
                    await SkipFinishedRunAsync(runId).ConfigureAwait(false);
                    return;
                }

                // AB#805/#806: a cancel that landed while the run was still queued left a
                // tombstone, so Register returned an already-cancelled token. Never
                // dispatch such a run: throwing here routes it through the same
                // cancellation catch a mid-drive cancel takes (Stopped + owner cleanup).
                runToken.ThrowIfCancellationRequested();

                using var scope = scopeFactory.CreateScope();

                // AB#555: branch on the persisted RunMode. Governed -> Queen,
                // APrime -> the ungoverned BaselineRunner; an unrecognized mode
                // throws here (fail loud) and is recorded as a failed run by the
                // catch below — never a silent governed fallback.
                var outcome = await dispatcher
                    .DispatchAsync(
                        record.Mode, Ulid.Parse(runId), record.Goal, record.WorkingDir,
                        record.Domain, scope.ServiceProvider, runToken)
                    .ConfigureAwait(false);
                runIndex.Complete(runId, outcome);
                logger.LogInformation("Run {RunId} finished: {Result}", runId, outcome.Result);

                // AB#455: report the terminal outcome back to the owner for
                // inbox-originated runs (no-op for HTTP runs). Verdict = the critic's
                // short note when present, so the owner gets the "why" not just the
                // status. Same scope's ICommsClient + configured ChannelId as AskOwner.
                var notifier = scope.ServiceProvider.GetRequiredService<IRunCompletionNotifier>();
                await notifier
                    .NotifyCompletedAsync(runId, runIndex.Get(runId)?.Status.ToString() ?? outcome.Result.ToString(),
                        outcome.CriticNotes, runToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (FindDelegateRestoreFailure(ex) is { } restoreFailed)
            {
                // AB#852: cancelled while a claude CLI delegate ran, and the delegate could not
                // put the sandbox's protected files back. The sandbox is not trusted, so the run
                // fails instead of staying Interrupted for a resume or Stopped. A host shutdown
                // still propagates; an owner stop keeps the drain loop going.
                logger.LogError(ex, "Run {RunId} failed: its delegate was cancelled and could not restore protected files: {Failures}",
                    runId, LogText.Escape(string.Join("; ", restoreFailed.RestoreFailures)));
                if (runIndex.Fail(runId, RunInterruption.DelegateRestoreFailedReason))
                {
                    await CleanupCancelledRunAsync(runId, RunStatus.Failed.ToString(), RunInterruption.DelegateRestoreFailedReason).ConfigureAwait(false);
                }
                else
                {
                    await SkipFinishedRunAsync(runId).ConfigureAwait(false);
                }

                if (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested)
            {
                if (await HandleRunCancellationAsync(runId, stoppingToken).ConfigureAwait(false))
                {
                    throw;
                }
            }
            catch (RunPausedException paused)
            {
                await PauseRunAsync(runId, paused).ConfigureAwait(false);
            }
            catch (ClarifyTimedOutException timedOut)
            {
                // ADR-0022 §1: an unanswered clarify safe-pauses the run to Stopped (no
                // refusal, no guessed answer); the owner is told and the topic closed.
                // AB#866: a question that never reached the owner gets its own reason.
                var reason = timedOut.Undelivered ? RunInterruption.ClarifyUndeliverableReason : RunInterruption.ClarifyTimedOutReason;
                logger.LogInformation("Run {RunId} stopped ({Reason}) on clarify round {Round}.", runId, reason, timedOut.Round);
                if (runIndex.MarkStopped(runId, reason))
                {
                    await CleanupCancelledRunAsync(runId, RunStatus.Stopped.ToString(), $"{reason}: {timedOut.Message}").ConfigureAwait(false);
                }
                else
                {
                    await SkipFinishedRunAsync(runId).ConfigureAwait(false);
                }
            }
            catch (JournalVerificationException ex)
            {
                // AB#849: an untrusted journal fails the run with the scan's reason; nothing replayed.
                logger.LogError(ex, "Run {RunId} stopped: its journal failed verification.", runId);
                if (runIndex.Fail(runId, RunInterruption.JournalFailedReason))
                {
                    await NotifyOwnerOfFailureAsync(runId, RunInterruption.JournalFailedReason, stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    await SkipFinishedRunAsync(runId).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Run {RunId} threw during execution.", runId);

                // AB#455: a run that threw before producing an Outcome still owes the
                // owner a result. Report Failed + the exception message (no-op for
                // non-inbox runs) — or, when the run was already final (stopped meanwhile),
                // that final state instead.
                if (runIndex.Fail(runId, ex.Message))
                {
                    await NotifyOwnerOfFailureAsync(runId, ex.Message, stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    await SkipFinishedRunAsync(runId).ConfigureAwait(false);
                }
            }
            finally
            {
                cancellation.Unregister(runId);
            }
        }

        // AB#502: a cancelled run did NOT complete — either the host is shutting down
        // (stoppingToken cancelled) or the owner sent /control stop (only the per-run
        // token cancelled, host alive). A stop closes the run's topic + map and tells the
        // owner; host-shutdown propagates (preserve shutdown semantics), a /control stop
        // is swallowed so the executor keeps draining the queue. Returns true to re-throw.
        //
        // ADR-0021 D1: an interruption is not a completion. A run interrupted by host
        // shutdown keeps its binding and open topic for RunResumptionService; only a run
        // that turned out to be final already gets the owner cleanup.
        internal async Task<bool> HandleRunCancellationAsync(string runId, CancellationToken stoppingToken)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                if (runIndex.MarkStopped(runId, RunInterruption.InterruptedReason))
                {
                    logger.LogInformation("Run {RunId} interrupted by host shutdown; its topic stays open for the resume.", runId);
                }
                else
                {
                    await SkipFinishedRunAsync(runId).ConfigureAwait(false);
                }

                return true;
            }

            runIndex.MarkStopped(runId, RunInterruption.StoppedReason);
            await CleanupCancelledRunAsync(runId, RunInterruption.StoppedReason).ConfigureAwait(false);
            logger.LogInformation("Run {RunId} stopped by owner control; continuing drain loop.", runId);
            return false;
        }

        // AB#852: the delegate's restore-failed cancellation, thrown as is or wrapped by a layer
        // above the delegate.
        private static DelegateRestoreFailedCanceledException FindDelegateRestoreFailure(Exception ex)
        {
            for (var current = ex; current is not null; current = current.InnerException)
            {
                if (current is DelegateRestoreFailedCanceledException restoreFailed)
                {
                    return restoreFailed;
                }

                if (current is AggregateException aggregate)
                {
                    return aggregate.InnerExceptions.Select(FindDelegateRestoreFailure).FirstOrDefault(found => found is not null);
                }
            }

            return null;
        }

        // ADR-0021 D3: the run's owner question timed out. It is Paused, not finished: no
        // completion notice, its topic stays open, and the executor moves on to the next
        // run. A run that was stopped meanwhile is reported as that final state instead.
        //
        // Not cancelled by a host shutdown: a run left Running here would be re-driven on
        // the next start and park on its question all over again. Bounded instead. A pause
        // transition that fails leaves the run Running (the next start resumes it, asking
        // again); it must not escape the catch it runs in and stop the drain loop.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "The pause transition runs inside the executor's catch; its failure is logged, "
                + "never allowed to end the drain loop.")]
        private async Task PauseRunAsync(string runId, RunPausedException paused)
        {
            try
            {
                using var bounded = new CancellationTokenSource(PauseTimeout);
                using var scope = scopeFactory.CreateScope();
                var pauses = scope.ServiceProvider.GetRequiredService<IRunPauseService>();
                if (!await pauses.PauseAsync(runId, paused.Step, paused.Question, bounded.Token).ConfigureAwait(false))
                {
                    await SkipFinishedRunAsync(runId).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Pausing run {RunId} failed; it stays Running until the next start resumes it.", runId);
            }
        }

        // AB#887: true when the resumed run must not be claimed. The pause service compares the
        // working tree with the pause and clears build output, as on the resume; a refusal puts
        // the run back to Paused and tells the owner. A run that turned final meanwhile gets its
        // final state reported. A check that throws fails the run, as any other fault before the
        // dispatch does (Failed persisted before Unregister, the AB#810 order); it never lets
        // the run start. A host shutdown propagates.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A check that cannot complete must neither start the run nor end the drain loop; "
                + "the run is failed, as the drive's own catch-all does.")]
        private async Task<bool> HeldBeforeStartAsync(string runId, CancellationToken stoppingToken)
        {
            RunStartCheck check;
            try
            {
                using var scope = scopeFactory.CreateScope();
                var pauses = scope.ServiceProvider.GetRequiredService<IRunPauseService>();
                check = await pauses.CheckBeforeStartAsync(runId, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Resumed run {RunId} not started: its working tree could not be checked.", runId);
                var failed = runIndex.Fail(runId, ex.Message);
                cancellation.Unregister(runId);
                if (failed)
                {
                    await NotifyOwnerOfFailureAsync(runId, ex.Message, stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    await SkipFinishedRunAsync(runId).ConfigureAwait(false);
                }

                return true;
            }

            if (check.Refusal is not { } refusal)
            {
                return false;
            }

            // Decided on the check's own swap, never a re-read: an owner answer can move the run
            // back to Pending (and queue it) as soon as the pause gate is released.
            logger.LogWarning("Resumed run {RunId} not started: {Reason}", runId, LogText.Escape(refusal.Message));
            if (!check.Repaused)
            {
                await SkipFinishedRunAsync(runId).ConfigureAwait(false);
            }

            return true;
        }

        // AB#827: the executor's own write found the run already final (stopped while
        // queued, or stopped outright meanwhile), so it is not driven further; the owner
        // still gets that final state and the topic closed, once.
        private async Task SkipFinishedRunAsync(string runId)
        {
            var status = runIndex.Get(runId)?.Status;
            logger.LogInformation("Run {RunId} is already {Status}; not driven further.", runId, status);
            if (status is { } final)
            {
                await CleanupCancelledRunAsync(runId, final.ToString()).ConfigureAwait(false);
            }
        }

        // The run/host token that aborted the run is already cancelled, so cleanup
        // (close the Telegram topic + drop the map + tell the owner) needs a FRESH,
        // bounded token — otherwise NotifyCompletedAsync would no-op on the cancelled
        // token and the topic would leak (the exact bug this fixes). Best-effort: a
        // cleanup failure is logged, never rethrown, so it cannot crash the drain loop.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "Cleanup on the cancel path is best-effort; its failure must "
                + "not mask the original cancellation or crash the drain loop.")]
        private async Task CleanupCancelledRunAsync(string runId, string status, string verdict = null)
        {
            try
            {
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var scope = scopeFactory.CreateScope();
                var notifier = scope.ServiceProvider.GetRequiredService<IRunCompletionNotifier>();
                await notifier.NotifyCompletedAsync(runId, status, verdict, cleanupCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Cleanup after cancelling run {RunId} failed; topic may linger open.", runId);
            }
        }

        // The execution scope is disposed once the catch runs, so the failure-path
        // notify takes its own scope to resolve the (singleton) notifier and its
        // scoped ICommsClient.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A failure-path notify that itself fails must not mask the "
                + "original run failure; it is logged and swallowed.")]
        private async Task NotifyOwnerOfFailureAsync(string runId, string error, CancellationToken ct)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var notifier = scope.ServiceProvider.GetRequiredService<IRunCompletionNotifier>();
                await notifier.NotifyCompletedAsync(runId, "Failed", error, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to report run {RunId} failure to owner.", runId);
            }
        }
    }
}
