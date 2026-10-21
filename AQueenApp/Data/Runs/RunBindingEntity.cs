namespace AQueen.App.Data.Runs
{
    // ADR-0021 D1: one row per run bound to an owner channel. ChannelId is the
    // resolved channel key (the configured default when the run named none), never
    // null. ThreadId is null when the run has no forum topic.
    public class RunBindingEntity
    {
        public string RunId { get; set; }

        public string ChannelId { get; set; }

        public int? ThreadId { get; set; }

        public DateTimeOffset BoundAt { get; set; }

        public DateTimeOffset? CompletionNotifiedAt { get; set; }

        public DateTimeOffset? TopicClosedAt { get; set; }

        // ADR-0021 D3: when the latest pause notice was delivered. A pause after it (or none
        // at all) is owed one, which the notice drain re-sends.
        public DateTimeOffset? PauseNotifiedAt { get; set; }
    }
}
