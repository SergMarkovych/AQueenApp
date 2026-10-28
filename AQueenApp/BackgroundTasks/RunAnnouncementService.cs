using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // AB#857: announces the runs POST /api/runs bound to an owner channel, off the request
    // path, each in its own scope (the binder and its Comms client are scoped). Up to
    // MaxConcurrentAnnouncements at once, so one slow Comms call (each is bounded at
    // RunChannelBinder.CommsCallTimeout) does not hold the runs queued behind it; a run
    // has one announcement, so there is no per-run order to keep. The binder already
    // logs and swallows every Comms failure.
    public sealed class RunAnnouncementService(
        RunAnnouncementQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<RunAnnouncementService> logger) : BackgroundService
    {
        internal const int MaxConcurrentAnnouncements = 4;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Parallel.ForEachAsync(
                        queue.DequeueAllAsync(stoppingToken),
                        new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentAnnouncements, CancellationToken = stoppingToken },
                        async (announcement, ct) => await AnnounceOneAsync(announcement, ct).ConfigureAwait(false))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host shutdown: announcements still queued are dropped (see RunAnnouncementQueue).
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
