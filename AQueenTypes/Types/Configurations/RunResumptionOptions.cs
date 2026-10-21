namespace AQueen.Types.Configurations
{
    // AB#838: how the startup resumption pass treats a run still Pending at boot (queued,
    // never claimed). One created within PendingRequeueWindow is re-enqueued; an older one
    // is closed as Failed, so an old queued goal never runs long after it was asked for.
    // Zero closes every Pending run. Negative or longer than MaxPendingRequeueWindow fails
    // the host at boot (ValidateOnStart).
    public class RunResumptionOptions
    {
        public const string SectionName = "RunResumption";

        public static readonly TimeSpan DefaultPendingRequeueWindow = TimeSpan.FromHours(24);

        public static readonly TimeSpan MaxPendingRequeueWindow = TimeSpan.FromDays(365);

        public TimeSpan PendingRequeueWindow { get; set; } = DefaultPendingRequeueWindow;

        // Null when usable; otherwise names the bad setting.
        public static string Validate(RunResumptionOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            var window = options.PendingRequeueWindow;
            return window < TimeSpan.Zero || window > MaxPendingRequeueWindow
                ? $"{SectionName}:{nameof(PendingRequeueWindow)} must be between 0 and {MaxPendingRequeueWindow.TotalDays} days (got {window})."
                : null;
        }
    }
}
