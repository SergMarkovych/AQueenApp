using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // ADR-0021 D3: the periodic leg of pause expiry, so an unanswered pause ends (and its
    // topic closes) on time rather than at the next answer or restart. The startup scan
    // and every answer expire pauses too. Each tick also re-sends owed pause notices.
    public sealed class PausedRunSweeper(
        IRunPauseService pauses,
        TimeProvider clock,
        ILogger<PausedRunSweeper> logger) : BackgroundService
    {
        internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(Interval, clock);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host shutting down.
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A failed sweep is retried at the next tick; it must not stop the host.")]
        internal async Task SweepOnceAsync(CancellationToken ct)
        {
            try
            {
                var expired = await pauses.ExpireDueAsync(ct).ConfigureAwait(false);
                if (expired > 0)
                {
                    logger.LogInformation("Stopped {Count} paused run(s) whose pause expired.", expired);
                }

                // ADR-0021 D3: a pause notice Comms did not take is retried without a restart.
                await pauses.SendOwedPauseNoticesAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Paused-run expiry sweep failed; retrying in {Interval}.", Interval);
            }
        }
    }
}
