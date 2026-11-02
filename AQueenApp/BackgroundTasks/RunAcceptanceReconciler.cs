using System.Diagnostics.CodeAnalysis;
using AQueen.App.Business.Run;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // AB#839: once per start, fills the run-list acceptance summary of every succeeded or failed
    // governed run that has a decision on disk but none on its row: runs judged before the
    // summary existed, and runs whose host died between writing a decision and recording it.
    // It records what GET /api/runs/{id}/acceptance serves (ServedAcceptance), and only where
    // the row still has none, so a verdict recorded meanwhile (a Light-lane audit) wins.
    // AB#880: an accepted lane skip without a verified audit record is recorded for review.
    // AB#888: so is a decision sealed in the legacy, run-unbound format: never accepted.
    // AB#854: failed runs are filled too, and an accepted decision of one is recorded for review.
    // Registered after RunResumptionService, so runs that pass closed are seen as succeeded.
    public sealed class RunAcceptanceReconciler(
        IRunIndex runIndex,
        RunStore runStore,
        ILogger<RunAcceptanceReconciler> logger,
        ILegacyLedgerGate legacyLedgerGate = null) : BackgroundService
    {
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "The reconcile is best-effort: a failed scan must not stop the host; rows without a summary are read per run.")]
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Off the startup path: the scan reads every run row.
            await Task.Yield();
            try
            {
                await ReconcileAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host stopping; the next start finishes the scan.
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Reconciling run acceptance summaries failed; it is retried on the next start.");
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "One unreadable decision must not stop the scan of the others; it is logged.")]
        internal async Task<int> ReconcileAsync(CancellationToken ct)
        {
            var candidates = runIndex.GetAll()
                .Where(r => r.Status is RunStatus.Succeeded or RunStatus.Failed
                    && r.Mode != RunMode.APrime && r.Acceptance is null)
                .ToList();
            var filled = 0;
            foreach (var record in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!Ulid.TryParse(record.RunId, out var runId))
                    {
                        continue;
                    }

                    var served = (await ServedAcceptance.ReadAsync(runStore, runId, record.Acceptance, legacyLedgerGate, ct).ConfigureAwait(false))?.ForRunStatus(record.Status).ForUnrecordedRow();
                    if (served is not null && runIndex.RecordAcceptance(record.RunId, served.Summary, onlyIfUnrecorded: true))
                    {
                        filled++;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Run {RunId}: its acceptance decision could not be read; it stays without a summary.", record.RunId);
                }
            }

            logger.LogInformation(
                "Acceptance summaries recorded for {Filled} of {Candidates} succeeded or failed run(s) without one.", filled, candidates.Count);
            return filled;
        }
    }
}
