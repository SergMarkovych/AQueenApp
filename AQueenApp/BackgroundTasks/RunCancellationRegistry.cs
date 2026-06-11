using System.Collections.Concurrent;

namespace AQueen.App.BackgroundTasks
{
    // Default IRunCancellationRegistry (AB#502). Singleton: the executor (a hosted
    // service) registers and the inbox consumer (a hosted service) cancels — both
    // outlive any request scope. Lifecycle is Register-in-execute / Unregister-in-
    // finally; no TTL or eviction, the finally is the only owner of teardown.
    public sealed class RunCancellationRegistry : IRunCancellationRegistry
    {
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _byRun =
            new(StringComparer.Ordinal);

        public CancellationToken Register(string runId, CancellationToken hostToken)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
            if (string.IsNullOrWhiteSpace(runId))
            {
                return cts.Token;
            }

            // A re-register under the same id (re-queued run) orphans the prior CTS;
            // dispose it so the linked-token registration does not leak.
            if (_byRun.TryRemove(runId, out var stale))
            {
                stale.Dispose();
            }

            _byRun[runId] = cts;
            return cts.Token;
        }

        public void Cancel(string runId)
        {
            if (string.IsNullOrWhiteSpace(runId) || !_byRun.TryGetValue(runId, out var cts))
            {
                return;
            }

            // Cancel races Unregister: the run can finish + Unregister (dispose) between
            // the TryGetValue above and this Cancel. A disposed CTS means the run already
            // ended — there is nothing left to cancel, so swallow it.
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Unregister(string runId)
        {
            if (!string.IsNullOrWhiteSpace(runId) && _byRun.TryRemove(runId, out var cts))
            {
                cts.Dispose();
            }
        }
    }
}
