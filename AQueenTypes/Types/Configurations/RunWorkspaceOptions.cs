namespace AQueen.Types.Configurations
{
    // Where a run may work (AB#809). A run edits files under its WorkingDir, so the
    // run-start surfaces (web UI, POST /api/runs, Telegram /goal) are confined to
    // these roots. Empty/absent = guard OFF (any existing directory, logged once at
    // startup). Configured = every entry must be an absolute path to an existing
    // directory, or the host fails at boot (ValidateOnStart).
    public class RunWorkspaceOptions
    {
        public const string SectionName = "RunWorkspace";

        public List<string> AllowedWorkingRoots { get; set; } = [];

        // Null when usable; otherwise names the first bad entry.
        public static string Validate(RunWorkspaceOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            foreach (var root in options.AllowedWorkingRoots ?? [])
            {
                if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                {
                    return $"{SectionName}:{nameof(AllowedWorkingRoots)} entry '{root}' is not an absolute path.";
                }

                if (!Directory.Exists(root))
                {
                    return $"{SectionName}:{nameof(AllowedWorkingRoots)} entry '{root}' is not an existing directory.";
                }
            }

            return null;
        }
    }
}
