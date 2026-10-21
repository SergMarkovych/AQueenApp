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

        // Working directory supplied to every run started from a Goal message whose
        // channel is NOT in ProjectChannels. A Telegram Goal carries only text; the
        // owner's repo root is set here. Must exist on disk when Enabled (the run
        // start fails otherwise). Remains the single-project fallback so a config
        // without ProjectChannels behaves exactly as before.
        public string DefaultWorkingDir { get; set; } = string.Empty;

        // AB#728: per-channel project routing. Maps a Comms channel id (the channel a
        // message arrived on) to the working directory runs for that channel start in,
        // so "the channel a message arrives on = the project". Empty (the default)
        // means every channel falls back to DefaultWorkingDir — i.e. single-project
        // behavior is unchanged. Ordinal keys: a channel id must match what Comms
        // stamps on InboundMessage.ChannelId exactly, or the run mis-routes.
        public Dictionary<string, string> ProjectChannels { get; set; } = new(StringComparer.Ordinal);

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

        // AB#806: how often RunProgressReporter checks each Telegram-bound run and posts
        // a step ping into its topic when the ledger advanced. 0 disables the pings;
        // a negative value is rejected at startup (see Validate). Seconds.
        public int ProgressIntervalSeconds { get; set; } = 60;

        // ADR-0021 D2: how long a processed inbound message's receipt is kept so a replay
        // after a restart is skipped. The replay window is one poll batch, so any value of
        // at least a day is ample; below 1 is rejected at startup (see Validate). Days.
        public int ReceiptRetentionDays { get; set; } = 7;

        // AB#806: null when the options are usable, otherwise why not. Bound with
        // ValidateOnStart so a bad value stops the host at boot.
        public static string Validate(InboxConsumerOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.ProgressIntervalSeconds < 0)
            {
                return $"{SectionName}:{nameof(ProgressIntervalSeconds)} must be >= 0 (0 disables progress pings); got {options.ProgressIntervalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}.";
            }

            return options.ReceiptRetentionDays < 1
                ? $"{SectionName}:{nameof(ReceiptRetentionDays)} must be >= 1; got {options.ReceiptRetentionDays.ToString(System.Globalization.CultureInfo.InvariantCulture)}."
                : null;
        }

        // AB#728: resolve the working dir for a run started from a message on
        // `channelId`. Returns the channel's mapped project dir when present and
        // non-blank, else DefaultWorkingDir. An empty/unknown channel always falls
        // back, so a config without ProjectChannels is byte-for-byte unchanged.
        public string ResolveWorkingDir(string channelId)
            => !string.IsNullOrEmpty(channelId)
                && ProjectChannels.TryGetValue(channelId, out var dir)
                && !string.IsNullOrWhiteSpace(dir)
                ? dir
                : DefaultWorkingDir;

        // AB#728: true when `channelId` is non-blank, a project map IS configured, and
        // the channel is NOT in it — i.e. the run falls back to DefaultWorkingDir
        // because the inbound channel key doesn't match any ProjectChannels key (a
        // likely operator misconfig: AQueen's keys must equal Comms' channel keys).
        // The caller logs this so the fallback is operator-visible. A blank channel or
        // an unconfigured map is normal single-channel mode, not a miss.
        public bool IsUnmappedChannelMiss(string channelId)
            => !string.IsNullOrEmpty(channelId)
                && ProjectChannels.Count > 0
                && !ProjectChannels.ContainsKey(channelId);

        // AB#729 (resume): the inverse of ResolveWorkingDir. Given a run's PERSISTED
        // working dir, find the channel id that maps to it, so a run resumed after a
        // host restart can be re-bound to its project channel (RunChannelMap is in-
        // memory and lost on restart). Returns null when no ProjectChannels entry
        // matches, or when 2+ match (ambiguous — can't attribute, so skip and let the
        // run fall back to the configured single channel). Trailing separators are
        // ignored and the compare is case-insensitive (Windows paths).
        public string ResolveChannelForWorkingDir(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
            {
                return null;
            }

            var normalized = NormalizeDir(workingDir);
            string match = null;
            foreach (var entry in ProjectChannels)
            {
                if (string.IsNullOrWhiteSpace(entry.Value)
                    || !string.Equals(NormalizeDir(entry.Value), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (match != null)
                {
                    return null;
                }

                match = entry.Key;
            }

            return match;
        }

        private static string NormalizeDir(string dir)
            => dir.TrimEnd('\\', '/');
    }
}
