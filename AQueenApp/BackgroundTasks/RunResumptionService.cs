using System.Diagnostics.CodeAnalysis;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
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
    // completed from its outcome.json when the run had recorded one, else Failed /
    // "Interrupted (not resumable)": nothing will ever drive it again, so it must not
    // read as Running. Resume is decided first, so the two never disagree.
    // Pending rows are left alone: this pass neither re-enqueues nor closes them.
    public sealed class RunResumptionService(
        IRunIndex runIndex,
        RunStore runStore,
        RunQueue queue,
        IRunChannelMap channelMap,
        IServiceScopeFactory scopeFactory,
        IOptions<InboxConsumerOptions> inboxOptions,
        ILogger<RunResumptionService> logger) : IHostedService
    {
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
            var resumed = 0;
            var notResumed = new List<string>();
            foreach (var record in runIndex.GetAll())
            {
                ct.ThrowIfCancellationRequested();

                if (!IsResumable(record))
                {
                    AddIfRunning(notResumed, record);
                    continue;
                }

                // AB#754: re-verify the ledger's HMAC hash-chain before re-driving a
                // resumed run. A tamper (mismatch) means the durable execution truth was
                // altered while the host was down — flag it and DO NOT resume, rather than
                // continue a run on top of a corrupted ledger. Torn-final-line and legacy
                // null-chain ledgers verify clean (handled in RunStore).
                if (Ulid.TryParse(record.RunId, out var verifyRunId))
                {
                    try
                    {
                        await runStore.ReadLedgerAsync(verifyRunId, ct).ConfigureAwait(false);
                    }
                    catch (LedgerChainVerificationException ex)
                    {
                        logger.LogError(ex,
                            "Ledger chain verification failed for run {RunId}; refusing to resume a tampered run.",
                            record.RunId);
                        AddIfRunning(notResumed, record);
                        continue;
                    }
                }

                // AB#729: RunChannelMap is in-memory and lost on restart, so a resumed
                // run would otherwise fall back to the single configured channel — the
                // human watching the project channel would never see its approval gate.
                // Re-bind the run to its project channel by reverse-mapping the PERSISTED
                // WorkingDir (the inverse of ResolveWorkingDir). No/ambiguous match =>
                // skip (Set ignores null), keeping the current single-channel fallback.
                RebindChannel(record);

                await queue.EnqueueAsync(record.RunId, ct).ConfigureAwait(false);
                resumed++;
                logger.LogInformation(
                    "Resuming interrupted run {RunId} (status {Status}); re-enqueued for journal replay.",
                    record.RunId, record.Status);
            }

            if (resumed > 0)
            {
                logger.LogInformation("Startup resumption re-enqueued {Count} interrupted run(s).", resumed);
            }

            CloseNotResumedRuns(notResumed);
        }

        private static void AddIfRunning(List<string> notResumed, RunRecord record)
        {
            if (record.Status == RunStatus.Running)
            {
                notResumed.Add(record.RunId);
            }
        }

        // A run whose outcome.json was written before the kill DID finish: it is completed
        // from that outcome (the same status mapping as the executor's Complete). Only a
        // run with no readable outcome is Failed. Both are conditioned on a live / Running
        // row, so a row anything else moved meanwhile is left as it is. The progress
        // document gets the terminal mark the executor would have written.
        private void CloseNotResumedRuns(List<string> runIds)
        {
            if (runIds.Count == 0)
            {
                return;
            }

            using var scope = scopeFactory.CreateScope();
            var phaseRecorder = scope.ServiceProvider.GetRequiredService<IRunPhaseRecorder>();
            foreach (var runId in runIds)
            {
                var hasId = Ulid.TryParse(runId, out var runUlid);
                var outcome = hasId ? runStore.TryReadOutcome(runUlid) : null;
                if (outcome is not null)
                {
                    if (runIndex.Complete(runId, outcome))
                    {
                        phaseRecorder.AppendIfRunStarted(runUlid, RunPhase.Finished);
                        logger.LogWarning(
                            "Run {RunId} was Running but had recorded its outcome; completed as {Result}.",
                            runId, outcome.Result);
                    }

                    continue;
                }

                if (!runIndex.Fail(runId, RunInterruption.NotResumableReason, RunStatus.Running))
                {
                    continue;
                }

                if (hasId)
                {
                    phaseRecorder.AppendIfRunStarted(runUlid, RunPhase.Failed);
                }

                logger.LogWarning(
                    "Run {RunId} was Running with nothing to resume it; marked Failed ({Reason}).",
                    runId, RunInterruption.NotResumableReason);
            }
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
