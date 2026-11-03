using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 AD-1: the run-start snapshot an add-only contract's writes are judged against: the
// paths of the files under the test roots and of the build configuration files when the run
// started, compared case-insensitively, so a case-only variant of an existing test is not new.
public sealed class TestEditSnapshot
{
    private readonly HashSet<string> _paths;
    private readonly Dictionary<string, int> _hooks;
    private readonly Dictionary<string, IReadOnlyList<string>> _sourceMaps;

    private TestEditSnapshot(IReadOnlyDictionary<string, string> runStart)
    {
        _paths = new HashSet<string>(runStart.Keys.Where(k => !TestEditRules.IsHookKey(k)), StringComparer.OrdinalIgnoreCase);
        _hooks = TestEditRules.HookCounts(runStart);
        _sourceMaps = TestEditRules.SourceMapsOf(runStart);
        FileHashes = runStart.Where(e => !TestEditRules.IsHookKey(e.Key)).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
    }

    // AB#885: the run-start content hash of each snapshot file by its exact relative path (a
    // link's entry is not a content hash), what the assertion canary trusts a file against.
    internal IReadOnlyDictionary<string, string> FileHashes { get; }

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

    // AB#891: the #line / #pragma checksum directives a C# file had at run start.
    internal IReadOnlyList<string> SourceMapsAtStart(string relativePath) => _sourceMaps.GetValueOrDefault(relativePath) ?? [];

    // AB#894: the C# files outside the test roots with test hooks at run start that are not as
    // they were then in workingDir (changed or gone), in path order.
    internal IReadOnlyList<string> HookedEdits(string workingDir) => TestEditRules.HookedEdits(_hooks, FileHashes, workingDir);
}

// ADR-0025 AD-1: the rules ITestEditPolicy and the ExistingFilesUnchangedCheck share. Test roots
// come from the contract (Planner.TestRootsGlob put them there); conditions (a) to (c).
internal static class TestEditRules
{
    // AB#874: run-start snapshot entries holding a C# file's test-hook count, not a hash. No file
    // name holds a NUL, so the key never collides with a path.
    private const string HookKeyPrefix = "\0test-hooks:";

    // AB#891: run-start snapshot entries holding a C# file's #line / #pragma checksum directives,
    // one per line, for every C# file (test roots included) that has any.
    private const string SourceMapKeyPrefix = "\0source-maps:";

    // A snapshot entry that is no file (a hook count, the directives of a file).
    internal static bool IsHookKey(string key) => key.StartsWith('\0');

    internal static Dictionary<string, IReadOnlyList<string>> SourceMapsOf(IReadOnlyDictionary<string, string> runStart)
        => runStart
            .Where(e => e.Key.StartsWith(SourceMapKeyPrefix, StringComparison.Ordinal))
            .ToDictionary(e => e.Key[SourceMapKeyPrefix.Length..], e => (IReadOnlyList<string>)e.Value.Split('\n'), StringComparer.OrdinalIgnoreCase);

    internal static Dictionary<string, int> HookCounts(IReadOnlyDictionary<string, string> runStart)
        => runStart
            .Where(e => e.Key.StartsWith(HookKeyPrefix, StringComparison.Ordinal) && int.TryParse(e.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            .ToDictionary(
                e => e.Key[HookKeyPrefix.Length..],
                e => int.Parse(e.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture),
                StringComparer.OrdinalIgnoreCase);

    // The step-0 snapshot of an add-only contract: content hashes of the files under the roots
    // and of the build configuration (a, c), plus the test-hook count of each C# file outside the
    // roots that has any (AB#874). AB#889: and the content hash of each such file (a same-count
    // edit could rewrite or swap a hook; AB#894: the run's assembly check judges such an edit).
    // AB#891: and the #line / #pragma checksum directives of each C# file that has any.
    internal static FileBaseline CaptureRunStart(string workingDir, string roots)
    {
        var (sources, failure) = CSharpSources(workingDir, trustStamps: false);
        var hooks = failure is null ? TestHookScanner.Count(sources, path => !IsUnderRoots(roots, path)) : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hooked = new HashSet<string>(hooks.Where(h => h.Value > 0).Select(h => h.Key), StringComparer.OrdinalIgnoreCase);
        var files = FileBaseline.Capture(workingDir, path => InSnapshot(roots, path) || hooked.Contains(path));
        if (files.IsOverEntryLimit || failure is not null)
        {
            return files.IsOverEntryLimit ? files : FileBaseline.FromHashes(new Dictionary<string, string>(files.Hashes) { [HookKeyPrefix] = "unreadable" });
        }

        var hashes = new Dictionary<string, string>(files.Hashes, StringComparer.Ordinal);
        foreach (var (path, count) in hooks.Where(h => h.Value > 0))
        {
            hashes[HookKeyPrefix + path] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        foreach (var (path, facts) in sources.Where(s => s.Value.SourceMaps.Count > 0))
        {
            hashes[SourceMapKeyPrefix + path] = string.Join('\n', facts.SourceMaps);
        }
        return FileBaseline.FromHashes(hashes);
    }

    // AB#891: a #line (other than default / hidden), #line span or #pragma checksum directive a write
    // would add to any C# file (AB#895: or Razor source) under an add-only contract (test roots
    // included); null when it adds none. Such a directive makes the PDB attribute code to another file or checksum, which the
    // assembly check reads; a directive the file had at run start stays allowed.
    internal static string SourceMapViolation(ExecutionContract contract, TestEditSnapshot snapshot, string relativePath, string content)
    {
        ArgumentNullException.ThrowIfNull(contract);
        if (RootsOf(contract) is null || content is null || string.IsNullOrEmpty(relativePath))
        {
            return null;
        }

        var path = NormalizeRelative(contract.Environment.WorkingDir, relativePath);
        return path is null || !HasCSharp(path) || AddedSourceMap((IsRazor(path) ? TestHookScanner.MarkupFacts(content) : TestHookScanner.Facts(content)).SourceMaps, snapshot?.SourceMapsAtStart(path) ?? []) is not { } added
            ? null
            : SourceMapReason(path, added);
    }

    // The first directive now holds more often than start did; null when none.
    private static string AddedSourceMap(IReadOnlyList<string> now, IReadOnlyList<string> start)
    {
        var counts = start.GroupBy(d => d, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        foreach (var directive in now)
        {
            if (counts.TryGetValue(directive, out var left) && left > 0)
            {
                counts[directive] = left - 1;
                continue;
            }
            return directive;
        }
        return null;
    }

    private static string SourceMapReason(string path, string directive)
        => $"'{path}' adds the directive '{directive}', which changes the file, line or checksum the compiler records for its code; #line and #pragma checksum directives cannot be added during a feature task";

    // AB#874: a test-framework hook (AssertionCanary.TestHookAttributes) a write would add to a C#
    // file outside the test roots; null when it adds none. A test root shares its assembly with
    // production code in a single-project repo, so a hook there would run before the old tests.
    // AB#889: the grading count over the tree as it would be after the write, so an alias or a
    // derived hook type written anywhere (a test root included) counts where it is applied. A file
    // is named only when this write raises its count above both run start and now. When the tree
    // cannot be listed, the written file is counted alone; grading still fails closed.
    // AB#894: a file with hooks at run start may be written when this write leaves its count at
    // or below run start (the syntax count has false positives); grading leaves the edit to the
    // run's assembly check (HookedEditFailure). One that raises the count is refused as frozen.
    internal static string TestHookViolation(ExecutionContract contract, TestEditSnapshot snapshot, string relativePath, string content)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var roots = RootsOf(contract);
        if (roots is null || content is null || string.IsNullOrEmpty(relativePath))
        {
            return null;
        }

        var path = NormalizeRelative(contract.Environment.WorkingDir, relativePath);
        if (path is null || !IsCSharp(path))
        {
            return null;
        }

        var (sources, failure) = CSharpSources(contract.Environment.WorkingDir, trustStamps: true);
        if (failure is not null)
        {
            sources.Clear();
        }
        bool Outside(string p) => !IsUnderRoots(roots, p);
        var now = TestHookScanner.Count(sources, Outside);
        sources[path] = TestHookScanner.Facts(content);
        var after = TestHookScanner.Count(sources, Outside);

        var atStart = snapshot?.HookCountAtStart(path) ?? 0;
        if (atStart > 0 && after.GetValueOrDefault(path) > atStart)
        {
            return FrozenHookReason(path, roots);
        }

        var added = after
            .Where(e => e.Value > (snapshot?.HookCountAtStart(e.Key) ?? 0) && e.Value > now.GetValueOrDefault(e.Key))
            .Select(e => e.Key)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
        return added switch
        {
            null => null,
            _ when string.Equals(added, path, StringComparison.OrdinalIgnoreCase) => HookReason(added, roots),
            _ => $"with '{path}' written, " + HookReason(added, roots),
        };
    }

    // AB#889: whether a write to relativePath under an add-only contract writes a C# file (AB#895: or
    // a Razor source, for its directives), by the normalized path ("Setup.cs." is Setup.cs on disk), so other writes skip the hook rule.
    internal static bool IsCSharpWrite(ExecutionContract contract, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return !string.IsNullOrEmpty(relativePath)
            && NormalizeRelative(contract.Environment.WorkingDir, relativePath) is { } path
            && HasCSharp(path);
    }

    // AB#889: only C# test projects are supported under add-only, so an F# or Visual Basic
    // source a write would create or change is refused; null for any other path or contract.
    internal static string NonCSharpSourceViolation(ExecutionContract contract, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(contract);
        if (RootsOf(contract) is null || string.IsNullOrEmpty(relativePath))
        {
            return null;
        }

        var path = NormalizeRelative(contract.Environment.WorkingDir, relativePath);
        return path is not null && IsNonCSharpSource(path) ? NonCSharpReason(path, "is written") : null;
    }

    internal static bool IsNonCSharpSource(string path)
        => NonCSharpSourceExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] NonCSharpSourceExtensions = [".fs", ".fsi", ".vb"];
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

    // What the run-start snapshot of an add-only contract holds. AB#889: and every F# or Visual
    // Basic source, so one created or changed fails grading.
    internal static bool InSnapshot(string roots, string relativePath)
        => IsUnderRoots(roots, relativePath) || IsFrozenBuildConfig(relativePath) || IsNonCSharpSource(relativePath);

    // (a) Null while every snapshot file keeps its path, letter case and content, no new file
    // takes the name of one in another letter case, and no build configuration file was added;
    // otherwise a plain reason naming the first file that broke it. A new file under a root is
    // allowed. A file deleted and re-added with the same bytes is the tree as it was; the
    // dispatcher refuses the re-add when it goes through a write tool. A C# file outside the
    // roots with test hooks at run start stays frozen here (no assembly check vouches for it).
    internal static string ExistingFilesChange(FileBaseline runStart, string workingDir, string roots)
        => ExistingFilesChange(runStart, workingDir, roots, out var hookedEdits)
            ?? (hookedEdits.Count > 0 ? FrozenHookReason(hookedEdits[0], roots) : null);

    // AB#894: as above, except that such a file changed or gone, with no test hook added to it,
    // is not a change here but listed in hookedEdits (path order): the run's assembly check
    // decides whether the edit stands (HookedEditFailure).
    internal static string ExistingFilesChange(FileBaseline runStart, string workingDir, string roots, out IReadOnlyList<string> hookedEdits)
    {
        ArgumentNullException.ThrowIfNull(runStart);
        var edits = new List<string>();
        hookedEdits = edits;
        var hooked = new HashSet<string>(HookCounts(runStart.Hashes).Where(h => h.Value > 0).Select(h => h.Key), StringComparer.OrdinalIgnoreCase);
        var now = FileBaseline.Capture(workingDir, path => InSnapshot(roots, path) || hooked.Contains(path));
        if (runStart.IsOverEntryLimit || now.IsOverEntryLimit)
        {
            return "the working folder has too many files to compare with how it was at the start, so the existing tests cannot be shown unchanged";
        }

        var before = runStart.Hashes.Where(e => !IsHookKey(e.Key)).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        var current = now.Hashes;
        foreach (var (path, hash) in before.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            var unchanged = current.TryGetValue(path, out var sourceHash) && string.Equals(sourceHash, hash, StringComparison.Ordinal);
            if (IsNonCSharpSource(path) && !unchanged)
            {
                return NonCSharpReason(path, current.ContainsKey(path) ? "was changed" : "was deleted or renamed");
            }
            if (hooked.Contains(path) && !IsUnderRoots(roots, path) && !unchanged)
            {
                edits.Add(path);
                continue;
            }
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
            if (IsNonCSharpSource(path))
            {
                return NonCSharpReason(path, "was added");
            }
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

        // AB#889: aliases and derived hook types come from every C# file, the roots included.
        var (sources, failure) = CSharpSources(workingDir, trustStamps: false);
        if (failure is not null)
        {
            return "the source files outside the test folders could not be read (" + failure + "), so no test setup code added there can be ruled out";
        }

        var atStart = HookCounts(runStart.Hashes);
        var now = TestHookScanner.Count(sources, path => !IsUnderRoots(roots, path));
        var added = now.Where(e => e.Value > atStart.GetValueOrDefault(e.Key)).Select(e => e.Key).Order(StringComparer.Ordinal).FirstOrDefault();
        if (added is not null)
        {
            return atStart.GetValueOrDefault(added) > 0 ? FrozenHookReason(added, roots) : HookReason(added, roots);
        }

        // AB#891: a #line / #pragma checksum directive added to any C# file, written through the
        // tools or not.
        var maps = SourceMapsOf(runStart.Hashes);
        return sources
            .OrderBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => AddedSourceMap(s.Value.SourceMaps, maps.GetValueOrDefault(s.Key) ?? []) is { } directive ? SourceMapReason(s.Key, directive) : null)
            .FirstOrDefault(r => r is not null);
    }

    // AB#889: the syntax facts of every C# file (AB#895: and Razor source) in the tree (no build
    // output, no link), keyed by its '/'-separated relative path. trustStamps: dispatch only (TestHookScanner.FactsOfFile).
    private static (Dictionary<string, TestHookScanner.SourceFacts> Sources, string Failure) CSharpSources(string workingDir, bool trustStamps)
    {
        TestHookScanner.TrimMemos();
        var sources = new Dictionary<string, TestHookScanner.SourceFacts>(StringComparer.OrdinalIgnoreCase);
        if (!WorkingTree.TryEnumerate(Path.GetFullPath(workingDir), out var entries))
        {
            return (sources, "the working tree is too large");
        }
        try
        {
            foreach (var entry in entries.Where(e => e.LinkTarget is null && e.FullPath is not null && HasCSharp(e.RelativePath)))
            {
                if (File.Exists(entry.FullPath))
                {
                    sources[entry.RelativePath] = TestHookScanner.FactsOfFile(entry.FullPath, trustStamps, IsRazor(entry.RelativePath));
                }
            }
            return (sources, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (sources, ex.Message);
        }
    }

    private static bool IsCSharp(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    // AB#895: a C# file or a Razor source, whose code blocks are C#; only its #line / #pragma
    // checksum directives are read (TestHookScanner.MarkupFacts).
    private static bool HasCSharp(string path) => IsCSharp(path) || IsRazor(path);

    private static readonly string[] RazorExtensions = [".razor", ".cshtml"];

    private static bool IsRazor(string path) => RazorExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    private static string FrozenHookReason(string path, string roots)
        => $"'{path}' holds test setup code and is frozen during a feature task; add new test files under {Folders(roots)} instead";

    // AB#894: the files in hooks (C# outside the roots with test hooks at run start) whose content
    // in workingDir differs from their hash in runStart, or that are gone, in path order.
    internal static IReadOnlyList<string> HookedEdits(IReadOnlyDictionary<string, int> hooks, IReadOnlyDictionary<string, string> runStart, string workingDir)
    {
        var hooked = new HashSet<string>(hooks.Where(h => h.Value > 0).Select(h => h.Key), StringComparer.OrdinalIgnoreCase);
        if (hooked.Count == 0)
        {
            return [];
        }

        var now = FileBaseline.Capture(workingDir, path => hooked.Contains(path)).Hashes;
        return runStart
            .Where(e => hooked.Contains(e.Key) && !(now.TryGetValue(e.Key, out var hash) && string.Equals(hash, e.Value, StringComparison.Ordinal)))
            .Select(e => e.Key)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    // AB#894: why the edits ExistingFilesChange listed in hookedEdits do not stand, given why the
    // run's assembly check does not vouch for the tree (unverified; null when it does).
    internal static string HookedEditFailure(IReadOnlyList<string> hookedEdits, string roots, string unverified)
        => hookedEdits is not { Count: > 0 } || unverified is null
            ? null
            : FrozenHookReason(hookedEdits[0], roots) + " (" + unverified + ")";

    // AB#894: an old-suite run with no assembly check cannot vouch for an edited file of hooks.
    internal static string UncheckedHookedEdit(string path)
        => $"test setup code outside the test folders cannot be ruled out: '{path}' had test setup code at the start of the task and was changed, and the built test assemblies were not checked";

    private static string NonCSharpReason(string path, string what)
        => $"F# or Visual Basic source '{path}' {what}; only C# test projects are supported for feature tasks";

    private static string HookReason(string path, string roots)
        => $"'{path}' adds test setup code (a test attribute, test initializer, fixture or test framework setting) outside the test folders; test setup code belongs in test files under {Folders(roots)}";

    private static string Folders(string roots)
        => string.Join(" or ", roots.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(r => r.EndsWith("**", StringComparison.Ordinal) ? r[..^"**".Length] : r));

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
