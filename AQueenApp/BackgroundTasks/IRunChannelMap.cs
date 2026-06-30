namespace AQueen.App.BackgroundTasks
{
    // Per-run channel correlation (AB#729). Records the Comms channel id a run was
    // started from (the channel its Goal message arrived on) keyed by the AQueen run
    // id, so every OUTBOUND call for that run — status reply, completion notice,
    // topic close, mid-run question, approval request — routes back to the same
    // channel the owner spoke on. Without it the run id alone cannot recover the
    // channel: the run queue and the engine carry only the id.
    //
    // Lifetime: singleton, the same argument as IRunTopicMap / IRunCompletionNotifier.
    // The inbox consumer (a hosted service) SETS the mapping on goal start; the
    // completion notifier / awaiter / approval gate READ it; the completion notifier
    // REMOVES it at the run's terminal seam. Pure in-memory, so every method is
    // synchronous.
    //
    // Back-compat: a run with no mapping (an HTTP-started run, or a single-channel
    // deployment where Comms stamps no channel id) returns null from Get, so callers
    // fall back to their configured single ChannelId and behavior is unchanged.
    public interface IRunChannelMap
    {
        // Records that `runId` runs on `channelId`. A null/blank channelId is ignored
        // (nothing stored) so Get falls back rather than pinning the run to "".
        void Set(string runId, string channelId);

        // The run's channel id, or null when the run has no mapping.
        string Get(string runId);

        // Clears the run's mapping. No-op for an unknown run.
        void Remove(string runId);
    }
}
