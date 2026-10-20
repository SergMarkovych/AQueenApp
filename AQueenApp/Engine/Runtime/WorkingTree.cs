using System.Runtime.InteropServices;

namespace AQueen.App.Engine.Runtime;

// AB#804: walks a working dir without following a symlink or junction. Each link is
// yielded once with its target instead, so a caller can record it: skipping it would let
// run_tests code hide a new test directory behind a junction, and following it reads
// outside the working dir. A reparse point that is not a link (a cloud-files placeholder,
// dedup) is walked as an ordinary file or directory.
internal static class WorkingTree
{
    private static readonly EnumerationOptions OneLevel = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
    };

    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct Entry(string RelativePath, string FullPath, string? LinkTarget);

    public static IEnumerable<Entry> Enumerate(string root)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            foreach (var info in pending.Pop().EnumerateFileSystemInfos("*", OneLevel))
            {
                var rel = Path.GetRelativePath(root, info.FullName).Replace('\\', '/');
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is { } target)
                {
                    yield return new Entry(rel, info.FullName, target);
                }
                else if (info is DirectoryInfo dir)
                {
                    pending.Push(dir);
                }
                else
                {
                    yield return new Entry(rel, info.FullName, null);
                }
            }
        }
    }

    // True when a link at linkPath could stand in for a path the glob matches: the link
    // itself, anything beneath it, or a glob root that lies beneath it.
    public static bool LinkCouldHideMatch(string linkPath, string glob)
    {
        if (GlobMatcher.Matches(linkPath, glob) || GlobMatcher.Matches(linkPath + "/x", glob))
        {
            return true;
        }
        var under = linkPath + "/";
        foreach (var part in glob.Split(','))
        {
            if (part.Trim().StartsWith(under, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
