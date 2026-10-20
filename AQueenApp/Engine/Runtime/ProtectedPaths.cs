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
// tests/ (where ReferenceTestsRunner mirrors the hidden suite) is deliberately not
// on this list: ambiguous-goal contracts expect the agent to author tests there,
// the runner overwrites it at run end anyway, and the standard contract already
// forbids tests/** through its ForbiddenActions.
internal static class ProtectedPaths
{
    internal const string FixtureMarkerFileName = "aqueen-fixture.json";

    private static readonly string[] WorkingDirRootFiles = [FixtureMarkerFileName];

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

        var name = Path.GetFileName(fullPath);
        var streamSeparator = name.IndexOf(':', StringComparison.Ordinal);
        if (streamSeparator >= 0)
        {
            name = name[..streamSeparator];
        }

        name = name.TrimEnd('.', ' ');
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
}
