using System.Threading.Channels;

namespace AQueen.App.BackgroundTasks
{
    // AB#857: a run POST /api/runs has Recorded on its owner channel, waiting for its Comms
    // announcement (topic, start ack). Goal and channel are the ones it was bound with.
    public sealed record RunAnnouncement(string RunId, string Goal, string ChannelId);

    // AB#857: hands the Comms half of a run's channel binding from the request to
    // RunAnnouncementService, so starting a run never waits on Telegram (each Comms call
    // may take up to RunChannelBinder.CommsCallTimeout). Singleton; unbounded like RunQueue.
    // In memory only: an announcement still queued at shutdown is dropped, which loses the
    // start ack and topic of that run, never the run or its binding row.
    public sealed class RunAnnouncementQueue
    {
        private readonly Channel<RunAnnouncement> _channel = Channel.CreateUnbounded<RunAnnouncement>(
            new UnboundedChannelOptions { SingleReader = true });

        public void Enqueue(RunAnnouncement announcement)
        {
            ArgumentNullException.ThrowIfNull(announcement);
            _channel.Writer.TryWrite(announcement);
        }

        public IAsyncEnumerable<RunAnnouncement> DequeueAllAsync(CancellationToken ct)
            => _channel.Reader.ReadAllAsync(ct);

        // Tests announce queued runs one at a time without the hosted loop.
        internal bool TryDequeue(out RunAnnouncement announcement) => _channel.Reader.TryRead(out announcement);
    }
}
