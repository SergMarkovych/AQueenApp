namespace AQueen.Types.Configurations
{
    // AB#820: where the host keeps its run records (ledger, journal, outcome, contract, audit and
    // blob files, one folder per run). Root unset: DefaultRoot, "runs" under the host's current
    // directory at startup, which is where the relative "runs" every store used before resolved,
    // so existing records stay where they are. Set: an absolute path, or the host fails at boot
    // (ValidateOnStart). Resolved once at startup to its real path (RunsRootPath).
    public class RunsRootOptions
    {
        public const string SectionName = "Runs";

        public string Root { get; set; }

        public static string DefaultRoot => Path.GetFullPath("runs");

        public string RootOrDefault => string.IsNullOrWhiteSpace(Root) ? DefaultRoot : Root;

        // Null when usable; otherwise names the bad setting.
        public static string Validate(RunsRootOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return string.IsNullOrWhiteSpace(options.Root) || Path.IsPathFullyQualified(options.Root)
                ? null
                : $"{SectionName}:{nameof(Root)} '{options.Root}' is not an absolute path.";
        }
    }
}
