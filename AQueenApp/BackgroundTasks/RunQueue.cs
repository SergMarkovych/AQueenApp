using System.Collections.Concurrent;
using System.Threading.Channels;

namespace AQueen.App.BackgroundTasks
{
    // Unbounded in-process queue of run ids awaiting background execution.
    // POST /api/runs enqueues; RunExecutionService drains. Singleton.
    public sealed class RunQueue
    {
        private readonly Channel<string> _channel = Channel.CreateUnbounded<string>(
            new UnboundedChannelOptions { SingleReader = true });

        // Every run id written in this process. The queue starts empty on every boot, so
        // an id in here is queued now or was dequeued by the executor (claimed / running /
        // ended): either way it must not be written again.
        private readonly ConcurrentDictionary<string, byte> _enqueued = new(StringComparer.Ordinal);

        public ValueTask EnqueueAsync(string runId, CancellationToken ct)
        {
            _enqueued.TryAdd(runId, 0);
            return _channel.Writer.WriteAsync(runId, ct);
        }

        // AB#838 / ADR-0021: the one entry point for re-enqueueing a run this process did
        // not start: the startup pass's Pending re-enqueue and the replayed /goal that
        // re-binds an orphaned run. False, and nothing written, when the run id was
        // already enqueued in this process. The executor's claim accepts any live status,
        // so a second write would drive the run twice.
        public async ValueTask<bool> TryRequeueAsync(string runId, CancellationToken ct)
        {
            if (!_enqueued.TryAdd(runId, 0))
            {
                return false;
            }

            await _channel.Writer.WriteAsync(runId, ct).ConfigureAwait(false);
            return true;
        }

        public IAsyncEnumerable<string> DequeueAllAsync(CancellationToken ct)
            => _channel.Reader.ReadAllAsync(ct);

        // Tests drive the executor one queued run at a time without its hosted loop.
        internal bool TryDequeue(out string runId) => _channel.Reader.TryRead(out runId);
    }
}
