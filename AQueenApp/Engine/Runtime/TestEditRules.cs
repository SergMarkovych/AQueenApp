using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 AD-1: the run-start snapshot an add-only contract's writes are judged against: the
// paths of the files under the test roots and of the build configuration files when the run
// started, compared case-insensitively, so a case-only variant of an existing test is not new.
public sealed class TestEditSnapshot
{
    private readonly HashSet<string> _paths;

    private TestEditSnapshot(IEnumerable<string> paths) => _paths = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);

    // Null when the contract is not add-only or the snapshot could not list the tree, so no
    // test-root path counts as new (fail closed).
    internal static TestEditSnapshot From(ExecutionContract contract, FileBaseline runStart)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return TestEditRules.RootsOf(contract) is null || runStart is null || runStart.IsOverEntryLimit
            ? null
            : new TestEditSnapshot(runStart.Hashes.Keys);
    }

    internal bool Contains(string relativePath) => _paths.Contains(relativePath);
}

// ADR-0025 AD-1: the rules ITestEditPolicy and the ExistingFilesUnchangedCheck share. Test roots
// come from the contract (Planner.TestRootsGlob put them there); conditions (a) to (c).
internal static class TestEditRules
{
    // (c) Analyzer and style settings MSBuild and the compiler pick up without being asked,
    // beyond the build and test configuration ProtectedPaths and project files already cover.
    private static readonly string[] AnalyzerConfigFileNames = ["stylecop.json", "BannedSymbols.txt"];

    private static readonly string[] AnalyzerConfigExtensions = [".editorconfig", ".globalconfig", ".ruleset"];

    // The test roots of an add-only contract (its ExistingFilesUnchangedCheck), null for any other.
    internal static string RootsOf(ExecutionContract contract)
        => contract?.SuccessCriteria?
            .Select(c => c.Check)
            .OfType<ExistingFilesUnchangedCheck>()
            .Select(c => c.Glob)
            .FirstOrDefault(g => !string.IsNullOrWhiteSpace(g));

    internal static TestPathClass Classify(ExecutionContract contract, TestEditSnapshot snapshot, string relativePath, bool addOnlyAllowed)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var roots = RootsOf(contract);
        if (roots is null || string.IsNullOrEmpty(relativePath))
        {
            return TestPathClass.Normal;
        }

        // A path that cannot be resolved is treated as frozen.
        var path = NormalizeRelative(contract.Environment.WorkingDir, relativePath);
        if (path is null || IsFrozenBuildConfig(path))
        {
            return TestPathClass.FrozenBuildConfig;
        }
        if (!IsUnderRoots(roots, path))
        {
            return TestPathClass.Normal;
        }
        return addOnlyAllowed && snapshot is not null && !snapshot.Contains(path)
            ? TestPathClass.AllowedNewTest
            : TestPathClass.FrozenExistingTest;
    }

    // (c) Build and test configuration at any depth: what ProtectedPaths freezes for every run,
    // project files (which flag-off runs may edit under ProjectShapes) and analyzer settings.
    internal static bool IsFrozenBuildConfig(string relativePath)
    {
        if (ProtectedPaths.IsBuildConfig(relativePath) || ProtectedPaths.IsProjectFile(relativePath))
        {
            return true;
        }

        var name = ProtectedPaths.SegmentName(relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty);
        return AnalyzerConfigFileNames.Any(file => string.Equals(name, file, StringComparison.OrdinalIgnoreCase))
            || AnalyzerConfigExtensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }

    // Under one of the "<dir>/**" roots, in any letter case.
    internal static bool IsUnderRoots(string roots, string relativePath)
    {
        var path = relativePath.Replace('\\', '/');
        return roots.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(root => root.EndsWith("/**", StringComparison.Ordinal))
            .Any(root => path.StartsWith(root[..^"**".Length], StringComparison.OrdinalIgnoreCase));
    }

    // What the run-start snapshot of an add-only contract holds.
    internal static bool InSnapshot(string roots, string relativePath)
        => IsUnderRoots(roots, relativePath) || IsFrozenBuildConfig(relativePath);

    // (a) Null while every snapshot file keeps its path, letter case and content, no new file
    // takes the name of one in another letter case, and no build configuration file was added;
    // otherwise a plain reason naming the first file that broke it. A new file under a root is
    // allowed. A file deleted and re-added with the same bytes is the tree as it was; the
    // dispatcher refuses the re-add when it goes through a write tool.
    internal static string ExistingFilesChange(FileBaseline runStart, string workingDir, string roots)
    {
        ArgumentNullException.ThrowIfNull(runStart);
        var now = FileBaseline.Capture(workingDir, path => InSnapshot(roots, path));
        if (runStart.IsOverEntryLimit || now.IsOverEntryLimit)
        {
            return "the working folder has too many files to compare with how it was at the start, so the existing tests cannot be shown unchanged";
        }

        var before = runStart.Hashes;
        var current = now.Hashes;
        foreach (var (path, hash) in before.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (!current.TryGetValue(path, out var currentHash))
            {
                var renamed = current.Keys.FirstOrDefault(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                return renamed is null
                    ? $"{Describe(path)} '{path}' was deleted or renamed; {Rule(path)}"
                    : $"{Describe(path)} '{path}' was renamed to '{renamed}'; {Rule(path)}";
            }
            if (!string.Equals(currentHash, hash, StringComparison.Ordinal))
            {
                return $"{Describe(path)} '{path}' was changed; {Rule(path)}";
            }
        }

        var folded = new HashSet<string>(before.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var path in current.Keys.Where(p => !before.ContainsKey(p)).Order(StringComparer.Ordinal))
        {
            if (folded.Contains(path))
            {
                return $"'{path}' has the name of an existing test file in another letter case; {Rule(path)}";
            }
            if (IsFrozenBuildConfig(path))
            {
                return $"build configuration file '{path}' was added; {Rule(path)}";
            }
        }
        return null;
    }

    private static string Describe(string path) => IsFrozenBuildConfig(path) ? "build configuration file" : "existing test file";

    private static string Rule(string path) => IsFrozenBuildConfig(path)
        ? "build configuration must stay as it was at the start of the task"
        : "tests that were there at the start must stay as they were; add new test files instead";

    // The path relative to workingDir with '/' separators, each segment without an alternate
    // data stream suffix or trailing dots / spaces (what the file system opens); null when it
    // cannot be resolved or leaves workingDir.
    private static string NormalizeRelative(string workingDir, string relativePath)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDir));
            var relative = Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(root, relativePath))).Replace('\\', '/');
            if (relative is ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                return null;
            }
            return string.Join('/', relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(ProtectedPaths.SegmentName));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
