using System.Globalization;
using System.Xml;
using System.Xml.Linq;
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

    // Ancestor files MSBuild, NuGet and the SDK resolver read from above the working dir.
    private static readonly HashSet<string> AncestorFiles = new(StringComparer.OrdinalIgnoreCase)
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

    // NuGet's names for a NuGet.config, in the order it looks for them in a folder.
    private static readonly string[] NuGetConfigNames = ["nuget.config", "NuGet.config", "NuGet.Config"];

    // The values NuGet reads as a path relative to the config file that holds them.
    private static readonly HashSet<string> PathValuedSections = new(StringComparer.Ordinal) { "packageSources", "fallbackPackageFolders", "auditSources" };

    private static readonly HashSet<string> PathValuedConfigKeys = new(StringComparer.Ordinal) { "globalPackagesFolder", "repositoryPath" };

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    private readonly string _baseDir;

    private string _restoreProperty;

    private HostTreeCopy(string baseDir, string root, string tree, string workingDir, IReadOnlyList<WorkingTree.Entry> entries, bool packagesMayBeImported)
    {
        _baseDir = baseDir;
        Root = root;
        Tree = tree;
        WorkingDir = workingDir;
        Entries = entries;
        PackagesMayBeImported = packagesMayBeImported;
    }

    // The real path of the temp dir holding the copy; callers may add their own folders here.
    public string Root { get; }

    // The copy's working dir.
    public string Tree { get; }

    // The real path of the working dir that was copied.
    public string WorkingDir { get; }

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
                return new HostTreeCopy(baseDir, realBase, tree, realWorkingDir, entries, packagesMayBeImported);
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

    // AB#869: NuGet merges every NuGet.config from the folder it restores in up to the drive
    // root, so one planted above the copy (in the host's temp dir) could redirect the copy's
    // restore: its packages folder, its sources. Given a config file, NuGet reads that file
    // alone, so the copy's restore (explicit, or implicit in its build or test) is pointed at one
    // the host writes into its own folder: the user-level configs and the NuGet.config files of
    // the copied chain, from the copy's root down to its working dir, merged as NuGet merges
    // them (machine-wide configs and any below the working dir are not read). The MSBuild
    // property to add to a dotnet build / test of the copy; null with a plain failure when a
    // config cannot be read.
    public string RestoreProperty(out string failure)
    {
        failure = null;
        if (_restoreProperty is not null)
        {
            return _restoreProperty;
        }

        var configs = UserNuGetConfigs();
        var chain = new List<string>();
        var copyRoot = Path.Combine(Root, "tree");
        for (var dir = new DirectoryInfo(Tree); dir is not null && WorkingDirPolicy.IsSameOrUnder(dir.FullName, copyRoot); dir = dir.Parent)
        {
            if (NuGetConfigNames.Select(n => Path.Combine(dir.FullName, n)).FirstOrDefault(File.Exists) is { } config)
            {
                chain.Add(config);
            }
        }
        chain.Reverse();
        configs.AddRange(chain.Select(c => (c, (string)null)));

        XDocument merged;
        try
        {
            merged = MergeNuGetConfigs(configs);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            failure = "a NuGet config could not be read: " + ex.Message;
            return null;
        }

        var path = Path.Combine(Root, "nuget", "NuGet.Config");
        if (path.Contains(';', StringComparison.Ordinal) || path.Contains('"', StringComparison.Ordinal))
        {
            failure = "the copy's temp dir cannot be named to the restore";
            return null;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path));
        merged.Save(path);
        _restoreProperty = $"\"-p:RestoreConfigFile={path}\"";
        return _restoreProperty;
    }

    // configs: lowest priority first, each a file and, for a missing user config, NuGet's default
    // content instead (null: the file is read). Per section, a <clear /> drops what the files
    // before it set and an item replaces one with the same name and key; a relative path value is
    // made absolute against its own file's folder, as NuGet reads it.
    internal static XDocument MergeNuGetConfigs(IReadOnlyList<(string Path, string Content)> configs)
    {
        ArgumentNullException.ThrowIfNull(configs);
        var sections = new List<(string Name, List<(string Key, XElement Item)> Items)>();
        foreach (var (path, content) in configs)
        {
            XDocument config;
            if (content is not null)
            {
                config = XDocument.Parse(content);
            }
            else
            {
                using var reader = XmlReader.Create(path, ReaderSettings);
                config = XDocument.Load(reader);
            }

            var folder = Path.GetDirectoryName(Path.GetFullPath(path));
            foreach (var section in config.Root?.Elements() ?? [])
            {
                var name = section.Name.LocalName;
                var index = sections.FindIndex(s => string.Equals(s.Name, name, StringComparison.Ordinal));
                if (index < 0)
                {
                    sections.Add((name, []));
                    index = sections.Count - 1;
                }

                var items = sections[index].Items;
                foreach (var item in section.Elements())
                {
                    if (string.Equals(item.Name.LocalName, "clear", StringComparison.Ordinal))
                    {
                        items.Clear();
                        continue;
                    }

                    var copy = new XElement(item);
                    if (string.Equals(copy.Name.LocalName, "add", StringComparison.Ordinal)
                        && (PathValuedSections.Contains(name) || (string.Equals(name, "config", StringComparison.Ordinal) && PathValuedConfigKeys.Contains((string)copy.Attribute("key") ?? string.Empty)))
                        && copy.Attribute("value") is { } value)
                    {
                        value.Value = Absolute(value.Value, folder);
                    }

                    var key = copy.Name.LocalName + "|" + ((string)copy.Attribute("key") ?? (string)copy.Attribute("name") ?? string.Empty);
                    items.RemoveAll(i => string.Equals(i.Key, key, StringComparison.Ordinal));
                    items.Add((key, copy));
                }
            }
        }

        return new XDocument(new XElement("configuration", sections.Select(s => new XElement(s.Name, s.Items.Select(i => i.Item)))));
    }

    // A value NuGet reads as a path relative to its config file, made absolute; a URL, an
    // absolute path or one naming an environment variable is left as written.
    private static string Absolute(string value, string folder)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Contains('%', StringComparison.Ordinal) || trimmed.Contains('$', StringComparison.Ordinal)
            || Path.IsPathFullyQualified(trimmed) || (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !uri.IsFile))
        {
            return value;
        }

        return Path.GetFullPath(Path.Combine(folder, trimmed));
    }

    // The user-level configs NuGet reads, lowest priority first: the additional files in the
    // user settings folder's config subfolder (by name, the first highest), then NuGet.Config,
    // or NuGet's default content when it does not exist yet (NuGet would create it).
    private static List<(string Path, string Content)> UserNuGetConfigs()
    {
        var folder = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NuGet")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "NuGet");
        var configs = new List<(string Path, string Content)>();
        var additional = Path.Combine(folder, "config");
        if (Directory.Exists(additional))
        {
            configs.AddRange(Directory.EnumerateFiles(additional, "*", SearchOption.TopDirectoryOnly)
                .Where(f => f.EndsWith(".config", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(Path.GetFileName(f), "NuGet.Config", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.OrdinalIgnoreCase)
                .Reverse()
                .Select(f => (f, (string)null)));
        }

        var user = Path.Combine(folder, "NuGet.Config");
        configs.Add(File.Exists(user)
            ? (user, null)
            : (user, "<configuration><packageSources><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" protocolVersion=\"3\" /></packageSources></configuration>"));
        return configs;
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
    // here can stop that walk; RestoreProperty (AB#869) replaces it instead.
    private static void WriteStoppers(string copyRoot)
    {
        foreach (var name in MsBuildStoppers)
        {
            File.WriteAllText(Path.Combine(copyRoot, name), name.EndsWith(".rsp", StringComparison.OrdinalIgnoreCase) ? string.Empty : "<Project />\n");
        }
        File.WriteAllText(Path.Combine(copyRoot, "global.json"), "{}\n");
    }
}
