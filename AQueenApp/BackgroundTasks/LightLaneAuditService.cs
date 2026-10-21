using System.Diagnostics.CodeAnalysis;
using AQueen.App.Engine.Repair;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // ADR-0023 D5: drains the Light-lane audit queue off the run's critical path. On start it
    // re-queues every pending audit whose signed marker verifies, so a host kill after the
    // sealed write does not drop an audit. One audit at a time, each in its own scope (the
    // Critic is scoped). A failed audit keeps its pending marker and is retried on the next start.
    public sealed class LightLaneAuditService(
        LightLaneAuditQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<LightLaneAuditService> logger) : BackgroundService
    {
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A failed restore scan must not stop the drain of new audits; the failure is logged.")]
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                var restored = await queue.RestorePendingAsync(stoppingToken).ConfigureAwait(false);
                if (restored > 0)
                {
                    logger.LogInformation("Restored {Count} pending Light-lane audit(s).", restored);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Restoring pending Light-lane audits failed; they stay pending for the next start.");
            }

            await foreach (var request in queue.DequeueAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await AuditOneAsync(request, stoppingToken).ConfigureAwait(false);
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A background worker must not terminate because one audit threw; the failure is logged and the audit stays pending.")]
        internal async Task AuditOneAsync(LightLaneAuditRequest request, CancellationToken ct)
        {
            try
            {
                var scope = scopeFactory.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    var auditor = scope.ServiceProvider.GetRequiredService<ILightLaneAuditor>();
                    await auditor.AuditAsync(request, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Light-lane audit of run {RunId} failed; it stays pending and is retried on the next start.", request.RunId);
            }
        }
    }
}
