namespace AQueen.App.Business.Project
{
    // AB#826: one lifecycle change at a time per project. Archiving holds it from its
    // active-runs check through the archived write, and a run start for the project holds it
    // from its archived check through the run's registration, so a run never registers on a
    // project that has just been archived. Held for milliseconds, never for a run's lifetime.
    public interface IProjectLifecycleGate
    {
        // Waits for the project's current holder; disposing the result releases the hold.
        ValueTask<IAsyncDisposable> AcquireAsync(string projectId, CancellationToken ct);
    }
}
