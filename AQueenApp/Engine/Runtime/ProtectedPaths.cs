using AQueen.App.Business.Run;

namespace AQueen.App.Engine.Runtime;

// AB#818: files no agent write tool may touch, whatever the contract's editable
// glob says ("**" included). aqueen-fixture.json at the working-dir root decides
// what the NEXT run copies and executes, so an agent able to edit it could arm a
// later run.
//
// Matched on the file name at the working-dir root, case-insensitively. The path is
// normalized first: Path.GetFullPath expands an 8.3 short name (AQUEEN~1.JSO) and
// drops trailing dots / spaces, an alternate data stream suffix (":$DATA") is cut,
// and the parent directory is also compared on its real path so a junction back to
// the working dir is caught. A path that cannot be normalized is treated as
// protected.
//
// AB#850: .git at any depth is protected too, the directory and everything under it
// and a ".git" file (a gitdir: pointer to another repo). Repo config there names
// programs git runs (core.fsmonitor, hooks, filter drivers), and no agent action needs
// to write it. Each segment is compared with its stream suffix and trailing dots /
// spaces cut, on the lexical path and again on the real path of the parent, so a link
// into a .git directory is caught.
//
// tests/ (where ReferenceTestsRunner mirrors the hidden suite) is deliberately not
// on this list: ambiguous-goal contracts expect the agent to author tests there,
// the runner overwrites it at run end anyway, and the standard contract already
// forbids tests/** through its ForbiddenActions.
internal static class ProtectedPaths
{
    internal const string FixtureMarkerFileName = "aqueen-fixture.json";

    private const string GitDirName = ".git";

    private static readonly string[] WorkingDirRootFiles = [FixtureMarkerFileName];

    private static readonly char[] SegmentSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    internal static bool IsProtected(string workingDir, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        string fullPath;
        string root;
        try
        {
            fullPath = Path.GetFullPath(Path.Combine(workingDir, relativePath));
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDir));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }

        if (IsInGitDir(root, fullPath))
        {
            return true;
        }

        var name = SegmentName(Path.GetFileName(fullPath));
        if (!WorkingDirRootFiles.Any(protectedName => string.Equals(name, protectedName, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null)
        {
            return false;
        }

        if (string.Equals(Path.TrimEndingDirectorySeparator(parent), root, WorkingDirPolicy.PathComparison))
        {
            return true;
        }

        var realParent = WorkingDirPolicy.RealPathOf(parent);
        var realRoot = WorkingDirPolicy.RealPathOf(root);
        return realParent is null
            || realRoot is null
            || string.Equals(realParent, realRoot, WorkingDirPolicy.PathComparison);
    }

    // A path that cannot be resolved to its real location is treated as inside .git.
    private static bool IsInGitDir(string root, string fullPath)
    {
        if (HasGitSegment(Path.GetRelativePath(root, fullPath)))
        {
            return true;
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null)
        {
            return false;
        }

        var realParent = WorkingDirPolicy.RealPathOf(parent);
        var realRoot = WorkingDirPolicy.RealPathOf(root);
        return realParent is null
            || realRoot is null
            || HasGitSegment(Path.GetRelativePath(realRoot, realParent));
    }

    private static bool HasGitSegment(string relativePath)
        => relativePath
            .Split(SegmentSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => string.Equals(SegmentName(segment), GitDirName, StringComparison.OrdinalIgnoreCase));

    // A segment without an alternate data stream suffix or trailing dots / spaces.
    private static string SegmentName(string segment)
    {
        var streamSeparator = segment.IndexOf(':', StringComparison.Ordinal);
        return (streamSeparator >= 0 ? segment[..streamSeparator] : segment).TrimEnd('.', ' ');
    }
}
