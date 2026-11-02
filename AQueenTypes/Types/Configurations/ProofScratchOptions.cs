namespace AQueen.Types.Configurations
{
    // AB#892 (ADR-0025 D1, ADR-0024 D4): the host-created root under which the feature proof makes
    // a fresh, empty scratch directory for each test process it starts (its TEMP, TMP and
    // DOTNET_CLI_HOME). Root unset: DefaultRoot, a host-owned directory under the AQueen data
    // directory (%LOCALAPPDATA%\AQueen\proof-scratch), never a child of %TEMP%. Set: an absolute
    // path, or the host fails at boot (ValidateOnStart). ADR-0024 Phase 3 re-roots it to the run
    // user's scratch root.
    public class ProofScratchOptions
    {
        public const string SectionName = "ProofScratch";

        public string Root { get; set; }

        public static string DefaultRoot => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AQueen", "proof-scratch");

        public string RootOrDefault => string.IsNullOrWhiteSpace(Root) ? DefaultRoot : Root;

        // Null when usable; otherwise names the bad setting.
        public static string Validate(ProofScratchOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return string.IsNullOrWhiteSpace(options.Root) || Path.IsPathFullyQualified(options.Root)
                ? null
                : $"{SectionName}:{nameof(Root)} '{options.Root}' is not an absolute path.";
        }
    }
}
