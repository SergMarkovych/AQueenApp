using System.Collections.Concurrent;

namespace AQueen.App.Business.Project
{
    // Singleton: the gates must outlive the scoped facades that take them. One semaphore per
    // project ever gated, never removed; that is bounded by the owner's projects.
    public sealed class ProjectLifecycleGate : IProjectLifecycleGate
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

        public async ValueTask<IAsyncDisposable> AcquireAsync(string projectId, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
            var gate = _gates.GetOrAdd(projectId, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            return new Release(gate);
        }

        private sealed class Release(SemaphoreSlim gate) : IAsyncDisposable
        {
            private int _released;

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    gate.Release();
                }

                return ValueTask.CompletedTask;
            }
        }
    }
}
