using System.Globalization;
using AQueen.App.Business.Run;

namespace AQueen.App.Engine.Runtime;

// AB#868 / AB#874: a host-owned copy of the working tree in a fresh temp dir outside it, laid out
// so it builds as the original does: the tree at the working dir's depth, the build files of each
// ancestor directory at the matching level above it, and empty MSBuild stoppers at the copy's
// root. Build output (BuildArtifactDirs) is not copied. The real tree is only read. Used by the
// assertion canary and by the old-suite run of add-only contracts; Dispose deletes the copy.
internal sealed class HostTreeCopy : IDisposable
{
    private const int MaxAncestorLevels = 16;

    // Ancestor files MSBuild, NuGet and the SDK resolver read from above the working dir. AB#887:
    // WorkingTreeFingerprint hashes the same names at every ancestor level.
    internal static readonly HashSet<string> AncestorFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Directory.Build.props",
        "Directory.Build.targets",
        "Directory.Build.rsp",
        "Directory.Packages.props",
        "Directory.Solution.props",
        "Directory.Solution.targets",
        "NuGet.config",
        "global.json",
    };

    // Written empty at the copy's root, so MSBuild's upward search ends there instead of reading
    // the host's temp dir and its parents. A file the copied chain has is found first.
    private static readonly string[] MsBuildStoppers =
    [
        "Directory.Build.props",
        "Directory.Build.targets",
        "Directory.Build.rsp",
        "Directory.Packages.props",
        "Directory.Solution.props",
        "Directory.Solution.targets",
    ];

    // Files whose presence in the copied chain means a project's packages may come from outside
    // its project file.
    private static readonly HashSet<string> PackageImportFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Directory.Build.props",
        "Directory.Build.targets",
        "Directory.Packages.props",
    };

    private readonly string _baseDir;

    private HostTreeCopy(string baseDir, string root, string tree, IReadOnlyList<WorkingTree.Entry> entries, bool packagesMayBeImported)
    {
        _baseDir = baseDir;
        Root = root;
        Tree = tree;
        Entries = entries;
        PackagesMayBeImported = packagesMayBeImported;
    }

    // The real path of the temp dir holding the copy; callers may add their own folders here.
    public string Root { get; }

    // The copy's working dir.
    public string Tree { get; }

    // The working-tree entries copied (relative paths as in the working dir).
    public IReadOnlyList<WorkingTree.Entry> Entries { get; }

    public bool PackagesMayBeImported { get; }

    // Null with a plain failure when the copy cannot be made. exclude: relative paths (as
    // WorkingTree lists them) left out of the copy; null copies every entry.
    public static HostTreeCopy Create(string workingDir, string prefix, Func<string, bool> exclude, out string failure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        var realWorkingDir = WorkingDirPolicy.RealPathOf(workingDir);
        if (realWorkingDir is null || !Directory.Exists(realWorkingDir))
        {
            failure = "the working dir does not exist";
            return null;
        }
        if (!WorkingTree.TryEnumerate(realWorkingDir, out var all))
        {
            failure = "the working tree is too large to copy";
            return null;
        }

        IReadOnlyList<WorkingTree.Entry> entries = exclude is null ? all : [.. all.Where(e => !exclude(e.RelativePath))];
        var baseDir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        var keep = false;
        try
        {
            var realBase = WorkingDirPolicy.RealPathOf(baseDir);
            if (realBase is null || WorkingDirPolicy.IsSameOrUnder(realBase, realWorkingDir) || WorkingDirPolicy.IsSameOrUnder(realWorkingDir, realBase))
            {
                failure = "its temp dir is not outside the working dir";
                return null;
            }

            try
            {
                var tree = CopyTree(realWorkingDir, entries, realBase);
                var copyRoot = Path.Combine(realBase, "tree");
                var packagesMayBeImported = Directory.EnumerateFiles(copyRoot, "*", SearchOption.AllDirectories)
                    .Any(f => PackageImportFiles.Contains(Path.GetFileName(f)));
                WriteStoppers(copyRoot);
                failure = null;
                keep = true;
                return new HostTreeCopy(baseDir, realBase, tree, entries, packagesMayBeImported);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure = "the working tree could not be copied: " + ex.Message;
                return null;
            }
        }
        finally
        {
            if (!keep)
            {
                Delete(baseDir);
            }
        }
    }

    public void Dispose() => Delete(_baseDir);

    private static void Delete(string baseDir)
    {
        try
        {
            Directory.Delete(baseDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of a host temp dir; the verdict is already decided.
        }
    }

    private static string CopyTree(string root, IReadOnlyList<WorkingTree.Entry> entries, string baseDir)
    {
        var ancestors = new List<DirectoryInfo>();
        for (var dir = Directory.GetParent(root); dir is not null && ancestors.Count < MaxAncestorLevels; dir = dir.Parent)
        {
            ancestors.Add(dir);
        }

        var levels = Enumerable.Range(1, ancestors.Count).Select(i => "d" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
        var tree = Path.Combine([baseDir, "tree", .. levels, "w"]);
        Directory.CreateDirectory(tree);
        for (var k = 0; k < ancestors.Count; k++)
        {
            var target = Path.GetFullPath(Path.Combine(tree, string.Concat(Enumerable.Repeat("../", k + 1))));
            foreach (var file in ancestors[k].EnumerateFiles().Where(f => AncestorFiles.Contains(f.Name) && !f.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                File.Copy(file.FullName, Path.Combine(target, file.Name), overwrite: true);
            }
        }

        foreach (var entry in entries.Where(e => e.FullPath is not null && File.Exists(e.FullPath)))
        {
            var destination = Path.Combine(tree, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            File.Copy(entry.FullPath, destination, overwrite: true);
        }
        return tree;
    }

    // Empty MSBuild files and a neutral global.json at the copy's root end MSBuild's and the SDK
    // resolver's upward search there; both take the nearest file, so one the copied chain has
    // is still found first. NuGet merges every NuGet.config up to the drive root, so no file
    // here can stop that walk.
    private static void WriteStoppers(string copyRoot)
    {
        foreach (var name in MsBuildStoppers)
        {
            File.WriteAllText(Path.Combine(copyRoot, name), name.EndsWith(".rsp", StringComparison.OrdinalIgnoreCase) ? string.Empty : "<Project />\n");
        }
        File.WriteAllText(Path.Combine(copyRoot, "global.json"), "{}\n");
    }
}
