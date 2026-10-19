using System.Collections.Concurrent;

namespace AQueen.App.BackgroundTasks
{
    // Default IRunCancellationRegistry (AB#502). Singleton: the executor (a hosted
    // service) registers and the inbox consumer (a hosted service) cancels — both
    // outlive any request scope. Lifecycle is Register-in-execute / Unregister-in-
    // finally; no TTL or eviction, the finally is the only owner of teardown.
    //
    // AB#805/#806: a Cancel that arrives before the run registers (the run is still
    // queued) leaves a tombstone so the later Register hands back an already-cancelled
    // token. A tombstone lives only until the run's Register (which consumes it) or
    // Unregister (which drops it).
    public sealed class RunCancellationRegistry : IRunCancellationRegistry
    {
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _byRun =
            new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, byte> _cancelledBeforeRegister =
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

            // Store BEFORE consuming the tombstone: a Cancel racing this Register either
            // sees the stored CTS on its re-check, or its tombstone is already in place
            // for the check below. Either way the run's token ends up cancelled.
            _byRun[runId] = cts;
            if (_cancelledBeforeRegister.TryRemove(runId, out _))
            {
                cts.Cancel();
            }

            return cts.Token;
        }

        public void Cancel(string runId)
        {
            if (string.IsNullOrWhiteSpace(runId))
            {
                return;
            }

            if (!_byRun.TryGetValue(runId, out var cts))
            {
                // Not registered yet (still queued): leave a tombstone for Register. Then
                // re-check, because a Register racing this call may have stored its CTS
                // after the miss above but checked for the tombstone before it landed.
                _cancelledBeforeRegister.TryAdd(runId, 0);
                if (!_byRun.TryGetValue(runId, out cts))
                {
                    return;
                }

                _cancelledBeforeRegister.TryRemove(runId, out _);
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
            if (string.IsNullOrWhiteSpace(runId))
            {
                return;
            }

            _cancelledBeforeRegister.TryRemove(runId, out _);
            if (_byRun.TryRemove(runId, out var cts))
            {
                cts.Dispose();
            }
        }
    }
}
