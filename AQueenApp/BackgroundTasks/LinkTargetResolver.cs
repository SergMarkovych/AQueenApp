using System.Runtime.InteropServices;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.BackgroundTasks
{
    // Where a link finally points: its full path and whether it is a directory.
    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct ResolvedLink(string FullPath, bool IsDirectory);

    // AB#879: the file-system half of "does this link stay inside the walked tree", so the
    // decision (LinkTargets.StaysInWalkedTree) can be tested without link privileges.
    internal interface ILinkTargetResolver
    {
        // Null when the link is dangling or cannot be resolved.
        ResolvedLink? Resolve(string linkPath);
    }

    internal sealed class FileSystemLinkTargetResolver : ILinkTargetResolver
    {
        public ResolvedLink? Resolve(string linkPath)
        {
            try
            {
                FileSystemInfo link = Directory.Exists(linkPath) ? new DirectoryInfo(linkPath) : new FileInfo(linkPath);
                var target = link.ResolveLinkTarget(returnFinalTarget: true);
                return target is { Exists: true }
                    ? new ResolvedLink(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName)), target is DirectoryInfo)
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    internal static class LinkTargets
    {
        private static readonly StringComparison PathComparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        // A link's target must exist, lie in the root, and sit under no skipped directory, so
        // the walk hashed whatever it exposes. A directory target named like a skipped
        // directory is itself skipped; a file target with such a name (a `build` script) is not.
        public static bool StaysInWalkedTree(string root, ResolvedLink? target)
        {
            if (target is not { } link || !IsSameOrUnder(link.FullPath, root))
            {
                return false;
            }

            var segments = Path.GetRelativePath(root, link.FullPath).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var directories = link.IsDirectory ? segments : segments[..^1];
            return !Array.Exists(directories, BuildArtifactDirs.Names.Contains);
        }

        public static bool IsSameOrUnder(string path, string dir)
            => string.Equals(path, dir, PathComparison)
                || path.StartsWith(Path.EndsInDirectorySeparator(dir) ? dir : dir + Path.DirectorySeparatorChar, PathComparison);
    }
}
