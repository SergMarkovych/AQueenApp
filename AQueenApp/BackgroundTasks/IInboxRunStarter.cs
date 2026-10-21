using AQueen.Messages;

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
        // Starts an observe-decide-act run for the goal in `workingDir`. Returns the
        // AQueen run id on success, or the run-start error (e.g. the working directory
        // is missing or outside the allowed roots, AB#809) so the owner can be told
        // why. AB#728: the caller resolves workingDir from
        // the message's channel (channel->project map) so the run lands in that
        // project; a null/blank workingDir means "use the configured DefaultWorkingDir".
        // Every started run stays inside the ExecutionContract — bounded,
        // approval-gated, no shell. AB#744: channelId (the inbound Comms channel) is
        // persisted on the RunRecord so a resumed run rebinds to it exactly.
        // ADR-0021 D2: inboxMessageId (the Comms message id; null when it has none) is
        // recorded with the run in one transaction; a message that already started a run
        // fails with RunErrorCodes.DuplicateInboundMessage.
        Task<Result<string>> StartAsync(string goal, string workingDir, string channelId, Guid? inboxMessageId, CancellationToken ct);
    }
}
