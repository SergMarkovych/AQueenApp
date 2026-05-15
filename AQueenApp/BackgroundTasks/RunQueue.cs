using System.Threading.Channels;

namespace AQueen.App.BackgroundTasks
{
    // Unbounded in-process queue of run ids awaiting background execution.
    // POST /api/runs enqueues; RunExecutionService drains. Singleton.
    public sealed class RunQueue
    {
        private readonly Channel<string> _channel = Channel.CreateUnbounded<string>(
            new UnboundedChannelOptions { SingleReader = true });

        public ValueTask EnqueueAsync(string runId, CancellationToken ct)
            => _channel.Writer.WriteAsync(runId, ct);

        public IAsyncEnumerable<string> DequeueAllAsync(CancellationToken ct)
            => _channel.Reader.ReadAllAsync(ct);
    }
}
