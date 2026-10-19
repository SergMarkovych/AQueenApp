using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;

namespace AQueen.App.Business.Run
{
    // RunWorkspace:AllowedWorkingRoots enforcement (AB#809). A directory is allowed
    // when it equals or sits under a root on a path-segment boundary ("C:\work" does
    // not admit "C:\workshop"), compared case-insensitively on Windows. GetFullPath
    // does not resolve reparse points, so the check is repeated on the real path
    // (every symlink/junction in the chain chased to its final target); a junction
    // under a root that points outside every root is rejected. Any resolution failure
    // rejects (fail closed).
    public sealed class WorkingDirPolicy(IOptions<RunWorkspaceOptions> options) : IWorkingDirPolicy
    {
        private const int MaxLinkHops = 40;

        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        private readonly string[] _roots = [.. (options.Value.AllowedWorkingRoots ?? []).Select(Normalize)];

        public bool IsEnforced => _roots.Length > 0;

        public IReadOnlyList<string> AllowedRoots => _roots;

        public bool IsAllowed(string workingDir)
        {
            if (!IsEnforced)
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(workingDir))
            {
                return false;
            }

            string fullPath;
            try
            {
                fullPath = Normalize(workingDir);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }

            if (!_roots.Any(root => IsSameOrUnder(fullPath, root)))
            {
                return false;
            }

            var realPath = ResolveRealPath(fullPath);
            if (realPath is null)
            {
                return false;
            }

            foreach (var root in _roots)
            {
                var realRoot = ResolveRealPath(root);
                if (realRoot is not null && IsSameOrUnder(realPath, realRoot))
                {
                    return true;
                }
            }

            return false;
        }

        private static string Normalize(string path)
            => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        private static bool IsSameOrUnder(string path, string root)
        {
            if (string.Equals(path, root, PathComparison))
            {
                return true;
            }

            var rootWithSeparator = Path.EndsInDirectorySeparator(root)
                ? root
                : root + Path.DirectorySeparatorChar;
            return path.StartsWith(rootWithSeparator, PathComparison);
        }

        private static string ResolveRealPath(string fullPath)
        {
            try
            {
                return ResolveChain(fullPath, 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        // realpath(3) semantics: resolve the parent chain first, then chase the leaf if
        // it is a link and resolve the target's own chain, so a link anywhere in the
        // path (leaf or ancestor) is followed. Null when the hop budget runs out.
        private static string ResolveChain(string path, int hops)
        {
            var parent = Path.GetDirectoryName(path);
            if (parent is null)
            {
                return path;
            }

            var realParent = ResolveChain(parent, hops);
            if (realParent is null)
            {
                return null;
            }

            var candidate = Path.Combine(realParent, Path.GetFileName(path));
            var info = new DirectoryInfo(candidate);
            if (info.LinkTarget is null)
            {
                return candidate;
            }

            if (hops >= MaxLinkHops)
            {
                return null;
            }

            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return target is null
                ? null
                : ResolveChain(Normalize(target.FullName), hops + 1);
        }
    }
}
