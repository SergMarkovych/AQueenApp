using System.Diagnostics.CodeAnalysis;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Types.Ids;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // AB#537: on host startup, re-enqueue runs that were interrupted by a previous
    // shutdown or hard kill so the executor re-drives them. Resume is side-effect
    // safe because re-running with the same runId replays the durable activity
    // journal (AB#528) rather than re-executing landed activities.
    //
    // Runs once at startup (StartAsync) — a fresh queue each restart means no
    // cross-restart duplicate enqueue, and each candidate is enqueued exactly once.
    public sealed class RunResumptionService(
        IRunIndex runIndex,
        RunStore runStore,
        RunQueue queue,
        ILogger<RunResumptionService> logger) : IHostedService
    {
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
            foreach (var record in runIndex.GetAll())
            {
                ct.ThrowIfCancellationRequested();

                if (!IsResumable(record))
                {
                    continue;
                }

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
