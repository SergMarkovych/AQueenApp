namespace AQueen.App.BackgroundTasks
{
    // Per-run Telegram forum-topic correlation (AB#453, ADR-0007 item 3). Maps an
    // AQueen run id (the awaiter's _pending key — contract.RunId.ToString(), the
    // value IInboxRunStarter.StartAsync returns) to the run's Telegram
    // message_thread_id, both directions. The inbox consumer uses it to route an
    // inbound /answer that arrived inside a run's topic back to the exact run, so a
    // bare /answer no longer has to be disambiguated by the single-awaiter fallback.
    //
    // Pure in-memory and synchronous: no I/O, so no Task-returning methods.
    public interface IRunTopicMap
    {
        // Records the run<->topic correlation in both directions. AB#806: a Telegram
        // thread id is only unique within one chat, so the topic is identified by
        // (channelId, messageThreadId). Callers pass the channel already resolved to
        // the configured default when blank (RunChannel.Resolve), so the write and the
        // inbound lookup use the same key.
        void Set(string runId, string channelId, int messageThreadId);

        // The run's topic thread id, or null when the run has no topic (topic
        // creation failed, or this run predates topic support).
        int? GetThreadId(string runId);

        // The run id owning the topic thread in that channel, or null when the
        // (channel, thread) pair maps to no run.
        string GetRunId(string channelId, int messageThreadId);

        // Clears both directions of the run's correlation. No-op for an unknown run.
        void Remove(string runId);
    }
}
