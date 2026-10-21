using System.Diagnostics.CodeAnalysis;
using AQueen.App.Engine.Repair;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // ADR-0023 D5: drains the Light-lane audit queue off the run's critical path. One
    // audit at a time, each in its own scope (the Critic is scoped). A queued audit that
    // has not run when the host stops is lost; the sample is statistical and the run's
    // own sealed decision is unaffected.
    public sealed class LightLaneAuditService(
        LightLaneAuditQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<LightLaneAuditService> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var request in queue.DequeueAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await AuditOneAsync(request, stoppingToken).ConfigureAwait(false);
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A background worker must not terminate because one audit threw; the failure is logged.")]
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
                logger.LogError(ex, "Light-lane audit of run {RunId} failed; no audit record was written.", request.RunId);
            }
        }
    }
}
