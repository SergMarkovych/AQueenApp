namespace AQueen.Types.Configurations
{
    // ADR-0025 AD-2 (AB#915): how long a preview record is kept under the runs root. A preview
    // older than Retention (by the time in its id) is deleted by the expiry pass. Zero, negative
    // or longer than MaxRetention fails the host at boot (ValidateOnStart).
    public class PreviewRecordOptions
    {
        public const string SectionName = "PreviewRecords";

        public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(7);

        public static readonly TimeSpan MaxRetention = TimeSpan.FromDays(365);

        public TimeSpan Retention { get; set; } = DefaultRetention;

        // Null when usable; otherwise names the bad setting.
        public static string Validate(PreviewRecordOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return options.Retention <= TimeSpan.Zero || options.Retention > MaxRetention
                ? $"{SectionName}:{nameof(Retention)} must be more than 0 and at most {MaxRetention.TotalDays} days (got {options.Retention})."
                : null;
        }
    }
}
