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
    //
    // AB#820: independently of the roots, a directory that overlaps the runs root (is it,
    // contains it, or sits inside it) is refused by every start / drive / project check. Both
    // sides are compared by full path and by real path, so a junction to the records and a
    // folder holding a linked runs root are both caught.
    public sealed class WorkingDirPolicy(IOptions<RunWorkspaceOptions> options, RunsRootPath runsRoot) : IWorkingDirPolicy
    {
        public static string RunsRootOverlapMessage(string runsRoot)
            => $"This folder contains AQueen's own run records ({runsRoot}), so a run can't work in it. Choose a different folder, or set {RunsRootOptions.SectionName}:{nameof(RunsRootOptions.Root)} outside it.";

        public static string UnresolvableMessage(string workingDir)
            => string.IsNullOrWhiteSpace(workingDir)
                ? "The run has no folder recorded, so it can't continue."
                : $"The run's folder {workingDir} could not be resolved, so the run can't continue.";

        private const int MaxLinkHops = 40;

        // Matches the platform default. A case-sensitive directory on Windows
        // (fsutil setCaseSensitiveInfo) is still compared case-insensitively, so two
        // names differing only in case there are treated as the same path.
        internal static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        private static readonly string[] UncDevicePrefixes = [@"\\?\UNC\", @"\\.\UNC\"];

        private static readonly string[] DevicePrefixes = [@"\\?\", @"\\.\"];

        private readonly string[] _roots = [.. (options.Value.AllowedWorkingRoots ?? []).Select(Normalize)];

        public bool IsEnforced => _roots.Length > 0;

        public IReadOnlyList<string> AllowedRoots => _roots;

        public bool IsAllowed(string workingDir) => Evaluate(workingDir) == WorkingDirVerdict.Allowed;

        // Enforced: containment is decided (lexically, then on the real path) BEFORE
        // the existence probe, so an outside path is OutsideRoots whether it exists or
        // not. Not enforced: any existing directory.
        public WorkingDirVerdict Evaluate(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
            {
                return IsEnforced ? WorkingDirVerdict.OutsideRoots : WorkingDirVerdict.NotFound;
            }

            if (!IsEnforced)
            {
                return Directory.Exists(workingDir) ? WorkingDirVerdict.Allowed : WorkingDirVerdict.NotFound;
            }

            string fullPath;
            try
            {
                fullPath = Normalize(workingDir);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return WorkingDirVerdict.OutsideRoots;
            }

            if (!_roots.Any(root => IsSameOrUnder(fullPath, root)))
            {
                return WorkingDirVerdict.OutsideRoots;
            }

            var realPath = ResolveLinks(fullPath);
            if (realPath is null)
            {
                return WorkingDirVerdict.OutsideRoots;
            }

            foreach (var root in _roots)
            {
                var realRoot = ResolveLinks(root);
                if (realRoot is not null && IsSameOrUnder(realPath, realRoot))
                {
                    return Directory.Exists(realPath) ? WorkingDirVerdict.Allowed : WorkingDirVerdict.NotFound;
                }
            }

            return WorkingDirVerdict.OutsideRoots;
        }

        public string RunsRoot => runsRoot.Full;

        public string ResolveRealPath(string workingDir) => RealPathOf(workingDir);

        public RunsRootOverlap EvaluateRunsRootOverlap(string workingDir)
        {
            var fullPath = FullPathOf(workingDir);
            var realPath = fullPath is null ? null : ResolveLinks(fullPath);
            if (realPath is null)
            {
                return RunsRootOverlap.Unresolvable;
            }

            string[] dirs = [fullPath, realPath];
            string[] roots = [runsRoot.Full, runsRoot.Real];
            return dirs.Any(dir => roots.Any(root => IsSameOrUnder(dir, root) || IsSameOrUnder(root, dir)))
                ? RunsRootOverlap.Overlaps
                : RunsRootOverlap.Clear;
        }

        // ResolveRealPath without the instance: AB#818 resolves reference-test sources,
        // holdout roots and mirror targets with the same rules.
        internal static string RealPathOf(string path)
        {
            var fullPath = FullPathOf(path);
            return fullPath is null ? null : ResolveLinks(fullPath);
        }

        // The path RealPathOf starts from: absolute, device prefix removed, trailing separator
        // trimmed, no link followed. Null for a blank or malformed path.
        internal static string FullPathOf(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                return Normalize(StripDevicePrefix(Path.GetFullPath(path)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        // AB#821: true for a path that is not on a local drive once the device prefix is
        // stripped — a UNC share (\\server\share, //server/share, \\?\UNC\...,
        // \\localhost\c$ included) or any other \\-rooted device path. Decided from the
        // string alone, so a network path is never probed.
        public static bool IsNetworkPath(string path)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            try
            {
                return StripDevicePrefix(Path.GetFullPath(path)).StartsWith(@"\\", StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        // \\?\C:\x and \\.\C:\x name C:\x, and \\?\UNC\host\share names \\host\share.
        // Any other device path is left as is. Callers pass GetFullPath output, so a
        // forward-slash spelling (//?/C:/x) is already in backslash form here.
        private static string StripDevicePrefix(string path)
        {
            if (!OperatingSystem.IsWindows())
            {
                return path;
            }

            foreach (var prefix in UncDevicePrefixes)
            {
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return @"\\" + path[prefix.Length..];
                }
            }

            foreach (var prefix in DevicePrefixes)
            {
                if (path.StartsWith(prefix, StringComparison.Ordinal) && Path.IsPathFullyQualified(path[prefix.Length..]))
                {
                    return path[prefix.Length..];
                }
            }

            return path;
        }

        private static string Normalize(string path)
            => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        internal static bool IsSameOrUnder(string path, string root)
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

        private static string ResolveLinks(string fullPath)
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

            // AB#826: a ':' past the drive root names a drive (Combine would return the
            // drive-relative "a:b" itself) or an NTFS stream, which hides a junction from
            // LinkTarget. Refused, as FileEditing.TryContain refuses it.
            var name = Path.GetFileName(path);
            if (name.Contains(':', StringComparison.Ordinal))
            {
                return null;
            }

            var candidate = Path.Combine(realParent, name);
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
