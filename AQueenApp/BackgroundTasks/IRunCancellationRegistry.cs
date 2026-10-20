namespace AQueen.App.BackgroundTasks
{
    // Per-run cancellation seam (AB#502). The run queue carries only a run id
    // string, so the executor and the inbox consumer cannot share a
    // CancellationTokenSource directly. The executor REGISTERS a run under its
    // id when it starts (linking the host-shutdown token), threads the returned
    // token into the queen, and UNREGISTERS in a finally; the inbox consumer
    // CANCELS by run id when the owner sends /control stop. In-memory, keyed by
    // AQueen run id — the same lifetime argument as IRunInputAwaiter: both ends
    // are hosted-service singletons that must share one table.
    public interface IRunCancellationRegistry
    {
        // Creates a CTS linked to hostToken, stores it under runId, and returns
        // its token. The executor passes the returned token (not the raw host
        // token) into the run so a /control stop can cancel just this run.
        // When Cancel(runId) already ran before this Register (the run was still
        // queued), the returned token is ALREADY cancelled; the CTS is stored as
        // usual so Unregister still disposes it.
        CancellationToken Register(string runId, CancellationToken hostToken);

        // Cancels the run's stored CTS if present. For a run not registered yet
        // (still queued) it records a "cancel requested before register" tombstone
        // that the run's next Register consumes, so a queued run cannot escape a
        // cancel. The tombstone is also dropped by Unregister.
        void Cancel(string runId);

        // AB#828: true while an executor in this process holds a registration for the
        // run (between its Register and its Unregister) — i.e. something will observe a
        // Cancel and record the run's final state.
        bool IsRegistered(string runId);

        // Removes and disposes the run's CTS and drops any pending tombstone.
        // Safe against double-unregister.
        void Unregister(string runId);
    }
}
