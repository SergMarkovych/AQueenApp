namespace AQueen.Types.Configurations
{
    // AB#838: how the startup resumption pass treats a run still Pending at boot (queued,
    // never claimed). One created within PendingRequeueWindow is re-enqueued; an older one
    // is closed as Failed, so an old queued goal never runs long after it was asked for.
    // Zero closes every Pending run. Negative or longer than MaxPendingRequeueWindow fails
    // the host at boot (ValidateOnStart).
    //
    // AB#882: MaxResumes caps how many times one run may be resumed (re-driven after a host
    // restart, or by an owner's answer to its pause); the resume past it fails the run. Below 1
    // fails the host at boot.
    public class RunResumptionOptions
    {
        public const string SectionName = "RunResumption";

        public const int DefaultMaxResumes = 5;

        public static readonly TimeSpan DefaultPendingRequeueWindow = TimeSpan.FromHours(24);

        public static readonly TimeSpan MaxPendingRequeueWindow = TimeSpan.FromDays(365);

        public TimeSpan PendingRequeueWindow { get; set; } = DefaultPendingRequeueWindow;

        public int MaxResumes { get; set; } = DefaultMaxResumes;

        // Null when usable; otherwise names the bad setting.
        public static string Validate(RunResumptionOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            var window = options.PendingRequeueWindow;
            if (window < TimeSpan.Zero || window > MaxPendingRequeueWindow)
            {
                return $"{SectionName}:{nameof(PendingRequeueWindow)} must be between 0 and {MaxPendingRequeueWindow.TotalDays} days (got {window}).";
            }

            return options.MaxResumes < 1
                ? $"{SectionName}:{nameof(MaxResumes)} must be at least 1 (got {options.MaxResumes})."
                : null;
        }
    }
}
