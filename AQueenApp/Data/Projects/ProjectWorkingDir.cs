namespace AQueen.App.Data.Projects
{
    // AB#821: the one definition of "same directory" for projects — uniqueness among
    // projects, a run request's WorkingDir against its project's, and attributing a
    // project-less run to the project whose directory it ran in. Full path, trailing
    // separator trimmed, compared case-insensitively on Windows (as WorkingDirPolicy
    // compares roots).
    public static class ProjectWorkingDir
    {
        public static StringComparison Comparison { get; } = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        public static StringComparer Comparer { get; } = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        // Null for a blank path or one GetFullPath rejects.
        public static string Normalize(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
            {
                return null;
            }

            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDir));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        public static bool AreSame(string normalizedLeft, string normalizedRight)
            => normalizedLeft is not null && string.Equals(normalizedLeft, normalizedRight, Comparison);
    }
}
