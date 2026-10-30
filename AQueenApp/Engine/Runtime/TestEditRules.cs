using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 AD-1: the run-start snapshot an add-only contract's writes are judged against: the
// paths of the files under the test roots and of the build configuration files when the run
// started, compared case-insensitively, so a case-only variant of an existing test is not new.
public sealed class TestEditSnapshot
{
    private readonly HashSet<string> _paths;
    private readonly Dictionary<string, int> _hooks;

    private TestEditSnapshot(IReadOnlyDictionary<string, string> runStart)
    {
        _paths = new HashSet<string>(runStart.Keys.Where(k => !TestEditRules.IsHookKey(k)), StringComparer.OrdinalIgnoreCase);
        _hooks = TestEditRules.HookCounts(runStart);
    }

    // Null when the contract is not add-only or the snapshot could not list the tree, so no
    // test-root path counts as new (fail closed).
    internal static TestEditSnapshot From(ExecutionContract contract, FileBaseline runStart)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return TestEditRules.RootsOf(contract) is null || runStart is null || runStart.IsOverEntryLimit
            ? null
            : new TestEditSnapshot(runStart.Hashes);
    }

    internal bool Contains(string relativePath) => _paths.Contains(relativePath);

    // AB#874: the test-framework hooks a C# file outside the test roots had at run start.
    internal int HookCountAtStart(string relativePath) => _hooks.GetValueOrDefault(relativePath);
}

// ADR-0025 AD-1: the rules ITestEditPolicy and the ExistingFilesUnchangedCheck share. Test roots
// come from the contract (Planner.TestRootsGlob put them there); conditions (a) to (c).
internal static class TestEditRules
{
    // AB#874: run-start snapshot entries holding a C# file's test-hook count, not a hash. No file
    // name holds a NUL, so the key never collides with a path.
    private const string HookKeyPrefix = "\0test-hooks:";

    internal static bool IsHookKey(string key) => key.StartsWith(HookKeyPrefix, StringComparison.Ordinal);

    internal static Dictionary<string, int> HookCounts(IReadOnlyDictionary<string, string> runStart)
        => runStart
            .Where(e => IsHookKey(e.Key) && int.TryParse(e.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            .ToDictionary(
                e => e.Key[HookKeyPrefix.Length..],
                e => int.Parse(e.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture),
                StringComparer.OrdinalIgnoreCase);

    // The step-0 snapshot of an add-only contract: content hashes of the files under the roots
    // and of the build configuration (a, c), plus the test-hook count of each C# file outside the
    // roots that has any (AB#874).
    internal static FileBaseline CaptureRunStart(string workingDir, string roots)
    {
        var files = FileBaseline.Capture(workingDir, path => InSnapshot(roots, path));
        var (hooks, failure) = HooksOutsideRoots(workingDir, roots);
        if (files.IsOverEntryLimit || failure is not null)
        {
            return files.IsOverEntryLimit ? files : FileBaseline.FromHashes(new Dictionary<string, string>(files.Hashes) { [HookKeyPrefix] = "unreadable" });
        }

        var hashes = new Dictionary<string, string>(files.Hashes, StringComparer.Ordinal);
        foreach (var (path, count) in hooks.Where(h => h.Value > 0))
        {
            hashes[HookKeyPrefix + path] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return FileBaseline.FromHashes(hashes);
    }

    // AB#874: a test-framework hook (AssertionCanary.TestHookAttributes) a write would add to a C#
    // file outside the test roots; null when it adds none. A test root shares its assembly with
    // production code in a single-project repo, so a hook there would run before the old tests.
    internal static string TestHookViolation(ExecutionContract contract, TestEditSnapshot snapshot, string relativePath, string content)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var roots = RootsOf(contract);
        if (roots is null || content is null || string.IsNullOrEmpty(relativePath))
        {
            return null;
        }

        var path = NormalizeRelative(contract.Environment.WorkingDir, relativePath);
        if (path is null || !IsCSharp(path) || IsUnderRoots(roots, path))
        {
            return null;
        }
        var atStart = snapshot?.HookCountAtStart(path) ?? 0;
        return AssertionCanary.TestHookCount(content) > atStart ? HookReason(path, roots) : null;
    }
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

        var before = runStart.Hashes.Where(e => !IsHookKey(e.Key)).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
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
        return AddedTestHook(runStart, workingDir, roots);
    }

    // AB#874: a C# file outside the test roots holding more test-framework hooks than at run
    // start (a new file counts from zero), including writes that bypassed the write tools.
    private static string AddedTestHook(FileBaseline runStart, string workingDir, string roots)
    {
        if (runStart.Hashes.ContainsKey(HookKeyPrefix))
        {
            return "the source files outside the test folders could not be read at the start, so no test setup code added there can be ruled out";
        }

        var (now, failure) = HooksOutsideRoots(workingDir, roots);
        if (failure is not null)
        {
            return "the source files outside the test folders could not be read (" + failure + "), so no test setup code added there can be ruled out";
        }

        var atStart = HookCounts(runStart.Hashes);
        var added = now.Where(e => e.Value > atStart.GetValueOrDefault(e.Key)).Select(e => e.Key).Order(StringComparer.Ordinal).FirstOrDefault();
        return added is null ? null : HookReason(added, roots);
    }

    // The test-hook count of every C# file outside the roots (no build output, no link).
    private static (Dictionary<string, int> Hooks, string Failure) HooksOutsideRoots(string workingDir, string roots)
    {
        var hooks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!WorkingTree.TryEnumerate(Path.GetFullPath(workingDir), out var entries))
        {
            return (hooks, "the working tree is too large");
        }
        try
        {
            foreach (var entry in entries.Where(e => e.LinkTarget is null && e.FullPath is not null && IsCSharp(e.RelativePath) && !IsUnderRoots(roots, e.RelativePath)))
            {
                if (File.Exists(entry.FullPath))
                {
                    hooks[entry.RelativePath] = AssertionCanary.TestHookCount(File.ReadAllText(entry.FullPath));
                }
            }
            return (hooks, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (hooks, ex.Message);
        }
    }

    private static bool IsCSharp(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static string HookReason(string path, string roots)
    {
        var folders = string.Join(" or ", roots.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(r => r.EndsWith("**", StringComparison.Ordinal) ? r[..^"**".Length] : r));
        return $"'{path}' adds test setup code (a test attribute, test initializer, fixture or test framework setting) outside the test folders; test setup code belongs in test files under {folders}";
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
