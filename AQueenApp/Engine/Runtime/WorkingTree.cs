using System.Runtime.InteropServices;

namespace AQueen.App.Engine.Runtime;

// AB#804: walks a working dir without following a symlink or junction out of it. Each link
// is yielded once with its target, so a caller can record it: skipping it would let
// run_tests code hide a new test directory behind a junction, and following it out reads
// outside the working dir. A directory link whose target resolves inside the working dir
// is also walked under the link's path, so an edit through the target's real path still
// changes what the link exposes; a link back to a directory already on the walked path is
// not expanded again. A reparse point that is not a link (a cloud-files placeholder, dedup)
// is walked as an ordinary file or directory.
// AB#835: a link target is expanded at most once per walk, so links that reach one
// directory by many paths (a junction diamond) stay linear; a later link to it is still
// yielded. A walk that visits more than maxEntries items fails rather than truncating. A
// directory with a BuildArtifactDirs name is skipped, not walked or counted: every caller
// drops those paths. AB#851: a file with such a name (a root `build` script) is walked.
// AB#887: a caller may pass its own set of skipped names (WorkingTreeFingerprint passes
// BuildArtifactDirs.NotFingerprinted); the default stays BuildArtifactDirs.Names.
internal static class WorkingTree
{
    internal const int MaxEntries = 100_000;

    private static readonly EnumerationOptions OneLevel = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
    };

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // For a link, FullPath is the resolved target when it lies inside the root, else null.
    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct Entry(string RelativePath, string? FullPath, string? LinkTarget);

    private sealed record Chain(string RealDir, Chain? Parent)
    {
        public bool Reaches(string dir)
        {
            for (var c = this; c is not null; c = c.Parent)
            {
                if (IsSameOrUnder(c.RealDir, dir))
                {
                    return true;
                }
            }
            return false;
        }
    }

    // False, with no entries, when the walk exceeds maxEntries: a caller must treat that as
    // a tree it could not see, never as an empty one.
    public static bool TryEnumerate(string root, out IReadOnlyList<Entry> entries, int maxEntries = MaxEntries, IReadOnlySet<string>? skippedDirs = null)
    {
        var skipped = skippedDirs ?? BuildArtifactDirs.Names;
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var found = new List<Entry>();
        var expandedTargets = new HashSet<string>(PathComparer);
        var visited = 0;
        var pending = new Stack<(DirectoryInfo Dir, string Prefix, Chain Chain)>();
        pending.Push((new DirectoryInfo(rootFull), string.Empty, new Chain(rootFull, null)));
        while (pending.Count > 0)
        {
            var (current, prefix, chain) = pending.Pop();
            foreach (var info in current.EnumerateFileSystemInfos("*", OneLevel))
            {
                if (info is DirectoryInfo && skipped.Contains(info.Name))
                {
                    continue;
                }
                if (++visited > maxEntries)
                {
                    entries = [];
                    return false;
                }
                var rel = prefix.Length == 0 ? info.Name : prefix + "/" + info.Name;
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is { } target)
                {
                    var resolved = ResolveInside(info, rootFull);
                    found.Add(new Entry(rel, resolved, target));
                    if (resolved is not null && info is DirectoryInfo && !chain.Reaches(resolved) && expandedTargets.Add(resolved))
                    {
                        pending.Push((new DirectoryInfo(resolved), rel, new Chain(resolved, chain)));
                    }
                }
                else if (info is DirectoryInfo dir)
                {
                    pending.Push((dir, rel, new Chain(Path.TrimEndingDirectorySeparator(dir.FullName), chain)));
                }
                else
                {
                    found.Add(new Entry(rel, info.FullName, null));
                }
            }
        }
        entries = found;
        return true;
    }

    // True when a link at linkPath could stand in for a path the glob matches: the link
    // itself, anything beneath it, or a glob root that lies beneath it.
    public static bool LinkCouldHideMatch(string linkPath, string glob) => LinkCouldHideMatch(linkPath, glob, anyDepthNames: false);

    // AB#913: anyDepthNames as GlobMatcher's; then a "**/<name>" part matches at any depth, so
    // anything under a link could match it.
    public static bool LinkCouldHideMatch(string linkPath, string glob, bool anyDepthNames)
    {
        if (GlobMatcher.Matches(linkPath, glob, anyDepthNames) || GlobMatcher.Matches(linkPath + "/x", glob, anyDepthNames))
        {
            return true;
        }
        var under = linkPath + "/";
        foreach (var part in glob.Split(','))
        {
            if (part.Trim().StartsWith(under, StringComparison.Ordinal) || (anyDepthNames && part.Trim().StartsWith("**/", StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ResolveInside(FileSystemInfo link, string rootFull)
    {
        try
        {
            var target = link.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null || !target.Exists)
            {
                return null;
            }
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName));
            return IsSameOrUnder(full, rootFull) ? full : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A link to an ancestor of a walked directory would re-walk it, so "same or under" is
    // checked against the candidate (dir) as the possible ancestor.
    private static bool IsSameOrUnder(string path, string dir)
        => string.Equals(path, dir, PathComparison)
            || path.StartsWith(dir + Path.DirectorySeparatorChar, PathComparison);
}
