using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // AB#857: announces the runs POST /api/runs bound to an owner channel, off the request
    // path. One at a time, each in its own scope (the binder and its Comms client are
    // scoped). The binder already logs and swallows every Comms failure.
    public sealed class RunAnnouncementService(
        RunAnnouncementQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<RunAnnouncementService> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var announcement in queue.DequeueAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await AnnounceOneAsync(announcement, stoppingToken).ConfigureAwait(false);
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A background worker must not stop because one announcement threw; the run itself is unaffected and the failure is logged.")]
        internal async Task AnnounceOneAsync(RunAnnouncement announcement, CancellationToken ct)
        {
            try
            {
                var scope = scopeFactory.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    var binder = scope.ServiceProvider.GetRequiredService<IRunChannelBinder>();
                    await binder.AnnounceAsync(announcement.RunId, announcement.Goal, announcement.ChannelId, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Announcing run {RunId} to its owner channel failed.", announcement.RunId);
            }
        }
    }
}
