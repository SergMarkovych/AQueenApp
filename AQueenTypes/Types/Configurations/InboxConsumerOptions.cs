namespace AQueen.Types.Configurations
{
    // Config for the Comms inbox consumer (AB#365). The consumer long-polls the
    // owner->AQueen inbox and drives runs from Telegram messages. Default-OFF:
    // the BackgroundService no-ops unless Enabled is true AND a Comms client is
    // configured, so existing behavior is unchanged when the section is absent.
    public class InboxConsumerOptions
    {
        public const string SectionName = "InboxConsumer";

        // Master feature flag. Empty/absent section => false => consumer no-ops.
        public bool Enabled { get; set; }

        // Working directory supplied to every run started from a Goal message.
        // A Telegram Goal carries only text; the owner's repo root is set here.
        // Must exist on disk when Enabled (the run start fails otherwise).
        public string DefaultWorkingDir { get; set; } = string.Empty;

        // Cursor passed on the first poll. Empty = from the beginning of the
        // inbox; the server advances NextCursor from there.
        public string StartCursor { get; set; } = string.Empty;

        // Channel id echoed on status NotifyMessage replies (owner routing).
        public string ChannelId { get; set; } = string.Empty;

        // Delay before retrying after a poll throws (transport blip / Comms down).
        // Keeps a hard failure loop from busy-spinning. Seconds.
        public int PollErrorBackoffSeconds { get; set; } = 5;

        // AB#449: how long an AskOwner action parks on IRunInputAwaiter before the
        // run safe-pauses (no fabricated answer). Default 1 hour gives a human time
        // to respond without leaving a run blocked indefinitely. Seconds.
        public int AnswerTimeoutSeconds { get; set; } = 3600;
    }
}
