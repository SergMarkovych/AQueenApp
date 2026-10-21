namespace AQueen.App.Data.Runs
{
    public sealed record RunBinding(
        string RunId,
        string ChannelId,
        int? ThreadId,
        DateTimeOffset BoundAt,
        DateTimeOffset? CompletionNotifiedAt,
        DateTimeOffset? TopicClosedAt,
        DateTimeOffset? PauseNotifiedAt = null);

    // ADR-0021 D1: the durable run -> (channel, topic) binding. The in-memory
    // IRunChannelMap / IRunTopicMap / owner-bound set are caches over it, rebuilt at
    // startup from the bindings still waiting for their completion notice.
    public interface IRunBindingStore
    {
        // Records the run as bound to `channelId` (null is stored as empty). A second
        // bind of the same run replaces the channel and keeps the rest of the row.
        void Bind(string runId, string channelId);

        // Records the run's forum topic. No-op for a run that is not bound.
        void SetTopic(string runId, int threadId);

        // Records that the run's completion notice was delivered. True when this call
        // recorded it, false when it was already recorded or the run is not bound.
        bool MarkCompletionNotified(string runId);

        void MarkTopicClosed(string runId);

        // ADR-0021 D3: the run's latest pause notice was delivered. No-op for an unbound run.
        void MarkPauseNotified(string runId);

        // Null when the run is not bound.
        RunBinding Get(string runId);

        // Every binding whose completion notice has not been delivered.
        IReadOnlyList<RunBinding> GetAwaitingCompletionNotice();
    }
}
