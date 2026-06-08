using System.Diagnostics.CodeAnalysis;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Ids;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // Drains RunQueue and executes each run off the request thread, so
    // POST /api/runs can return 202 immediately. One run at a time at v1
    // (SingleReader queue) — concurrency is a later tuning concern.
    public sealed class RunExecutionService(
        RunQueue queue,
        IServiceScopeFactory scopeFactory,
        IRunIndex runIndex,
        ILogger<RunExecutionService> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var runId in queue.DequeueAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await ExecuteRunAsync(runId, stoppingToken).ConfigureAwait(false);
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A background worker must not terminate because one run threw; "
                + "the failure is recorded against the run and the loop continues.")]
        private async Task ExecuteRunAsync(string runId, CancellationToken ct)
        {
            var record = runIndex.Get(runId);
            if (record is null)
            {
                logger.LogWarning("Dequeued run {RunId} has no index record; skipping.", runId);
                return;
            }

            runIndex.MarkRunning(runId);

            try
            {
                using var scope = scopeFactory.CreateScope();
                var queen = scope.ServiceProvider.GetRequiredService<Queen>();
                var outcome = await queen
                    .RunAsync(Ulid.Parse(runId), record.Goal, record.WorkingDir, record.Domain, ct)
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
                        outcome.CriticNotes, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Host is shutting down — leave the run in its current state.
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Run {RunId} threw during execution.", runId);
                runIndex.Fail(runId, ex.Message);

                // AB#455: a run that threw before producing an Outcome still owes the
                // owner a result. Report Failed + the exception message (no-op for
                // non-inbox runs).
                await NotifyOwnerOfFailureAsync(runId, ex.Message, ct).ConfigureAwait(false);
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
