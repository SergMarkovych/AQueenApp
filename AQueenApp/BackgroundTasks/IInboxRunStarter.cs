namespace AQueen.App.BackgroundTasks
{
    // Seam between the Comms inbox consumer and the run-start surface (AB#365).
    // The consumer maps a Telegram Goal message to a started AQueen run through
    // this interface, so it can be unit-tested with a fake starter and the
    // observe-decide-act engine stays untouched. The default implementation
    // delegates to IRunFacade.StartRunAsync, supplying the configured working
    // directory (a Goal message carries only text).
    public interface IInboxRunStarter
    {
        // Starts an observe-decide-act run for the goal. Returns the AQueen run id
        // on success, or null if the run could not be started (e.g. the configured
        // working directory is missing). Every started run stays inside the
        // ExecutionContract — bounded, approval-gated, no shell.
        Task<string> StartAsync(string goal, CancellationToken ct);
    }
}
