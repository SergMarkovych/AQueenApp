namespace AQueen.App.Data.Projects
{
    // AB#821: how project directory keys compare. A key is always
    // IWorkingDirPolicy.ResolveRealPath of the directory — the same real path the
    // allowed-roots check judges — so uniqueness among projects, a run request's
    // WorkingDir against its project's, and attributing a project-less run all agree
    // on "same directory". Compared case-insensitively on Windows, as WorkingDirPolicy
    // compares roots.
    public static class ProjectWorkingDir
    {
        public static StringComparison Comparison { get; } = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        public static StringComparer Comparer { get; } = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        public static bool AreSame(string leftKey, string rightKey)
            => leftKey is not null && string.Equals(leftKey, rightKey, Comparison);
    }
}
