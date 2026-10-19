namespace AQueen.App.BackgroundTasks
{
    // Owner-facing text slices shared by the inbox consumer, the run->channel binder
    // and the progress reporter, so a run reads the same in every Telegram message.
    internal static class RunText
    {
        // First 8 chars identify a run in a chat message; the full Ulid is noise.
        internal static string ShortId(string runId)
            => string.IsNullOrEmpty(runId) || runId.Length <= 8 ? runId : runId[..8];

        // ~80 chars keeps a goal echo readable on a phone.
        internal static string TruncateGoal(string text)
            => string.IsNullOrEmpty(text) || text.Length <= 80 ? text : text[..80] + "...";

        internal static string Truncate(string text)
            => string.IsNullOrEmpty(text) || text.Length <= 120 ? text : text[..120] + "...";
    }
}
