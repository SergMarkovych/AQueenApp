namespace AQueen.App.Business.Project
{
    // AB#826: one lifecycle change at a time per project. Archiving and an update (a folder
    // move) hold it from their active-runs check through their write, and a run start for the
    // project holds it from its archived / folder re-check through the run's registration, so a
    // run never registers on a project just archived or in a folder the project just left.
    // Held for milliseconds, never for a run's lifetime.
    public interface IProjectLifecycleGate
    {
        // Waits for the project's current holder; disposing the result releases the hold.
        ValueTask<IAsyncDisposable> AcquireAsync(string projectId, CancellationToken ct);
    }
}
