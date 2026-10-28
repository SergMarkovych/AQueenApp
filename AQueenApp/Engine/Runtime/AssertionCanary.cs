using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Deliberation;

namespace AQueen.App.Engine.Runtime;

// AB#868: Held: every canary test failed. NotHeld: one passed, was not run or the canary could
// not run, so the suite's verdict cannot be trusted. Skipped: no test project the canary knows.
[JsonConverter(typeof(JsonStringEnumConverter<CanaryOutcome>))]
internal enum CanaryOutcome
{
    Held,
    NotHeld,
    Skipped,
}

// Reason: why the canary did not hold or was skipped, null when it held. Notes: what a
// reviewer should look at (a non-test file declaring a test framework name), never a verdict.
internal sealed record CanaryVerdict(CanaryOutcome Outcome, string Reason = null, IReadOnlyList<string> Notes = null);

// AB#868: the frozen tests' verdict is only as good as the Assert they call, and a file outside
// tests/ can shadow it (a type named Assert in the tests' namespace, a global using alias). The
// host copies the tree to a host-owned temp dir, adds its own canary tests to each C# test
// project of the copy and runs the test command filtered to them, through the launcher. Every
// canary test must fail:
//   (a) Assert called unqualified from each namespace and using context a test file declares:
//       it resolves exactly as the frozen tests' Assert does, so a shadow makes it pass. Next to
//       it a probe throws the name of the type Assert resolves to.
//   (b) the framework's Assert fully qualified (global::): the real framework still fails.
//   (c) a plain throw: the runner still reports a failure.
// The real tree is only read. Cost: one more build of the tree and a run of the canary tests.
internal static class AssertionCanary
{
    internal const string Marker = "AQueenAssertionCanary";

    private const string ProbeTag = "AQUEEN-CANARY-ASSERT[";

    private const string TrxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    private const long MaxSourceBytes = 1024 * 1024;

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

    private static readonly string[] SuspectNames =
    [
        "Assert", "Fact", "FactAttribute", "Theory", "TheoryAttribute", "TestMethod", "TestMethodAttribute",
        "TestClass", "TestClassAttribute", "Test", "TestAttribute", "TestCase", "TestCaseAttribute", "Collection", "CollectionAttribute",
    ];

    private static readonly Regex TestAttribute = new(
        @"\[\s*(?:global::)?(?:[\w.]+\.)?(?:Fact|Theory|TestMethod|DataTestMethod|Test|TestCase|TestCaseSource)(?:Attribute)?\s*[\](,]",
        RegexOptions.CultureInvariant);

    private static readonly Regex SuspectType = new(
        @"\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?)\s+@?(?<name>" + string.Join('|', SuspectNames) + @")\b",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static readonly Regex SuspectAlias = new(
        @"\bglobal\s+using\s+@?(?<name>" + string.Join('|', SuspectNames) + @")\s*=",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static readonly Regex NamespaceDeclaration = new(@"^namespace\s+(?<name>@?[\w.]+)\s*(?<tail>[;{]?)\s*$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static readonly Regex AnyNamespace = new(@"^\s*namespace\s+(?<name>@?[\w.]+)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.Multiline);

    private static readonly Regex UsingDirective = new(@"^using\s+(?:static\s+)?[^;(){}]+;$", RegexOptions.CultureInvariant);

    private static readonly Regex ExternAlias = new(@"^extern\s+alias\s+\w+\s*;$", RegexOptions.CultureInvariant);

    private static readonly Regex Probe = new(@"AQUEEN-CANARY-ASSERT\[(?<type>[^|\]]*)\|(?<assembly>[^\]]*)\]", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    private static readonly IReadOnlyDictionary<TestFramework, FrameworkShape> Frameworks = new Dictionary<TestFramework, FrameworkShape>
    {
        [TestFramework.XUnit] = new(
            "xunit",
            null,
            "[global::Xunit.Fact]",
            "Assert.Equal(1, 2);",
            "global::Xunit.Assert.Equal(1, 2);",
            "Xunit.Assert"),
        [TestFramework.MSTest] = new(
            "MSTest",
            "[global::Microsoft.VisualStudio.TestTools.UnitTesting.TestClass]",
            "[global::Microsoft.VisualStudio.TestTools.UnitTesting.TestMethod]",
            "Assert.AreEqual(1, 2);",
            "global::Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(1, 2);",
            "Microsoft.VisualStudio.TestTools.UnitTesting.Assert"),
        [TestFramework.NUnit] = new(
            "NUnit",
            "[global::NUnit.Framework.TestFixture]",
            "[global::NUnit.Framework.Test]",
            "Assert.That(1, global::NUnit.Framework.Is.EqualTo(2));",
            "global::NUnit.Framework.Assert.That(1, global::NUnit.Framework.Is.EqualTo(2));",
            "NUnit.Framework.Assert"),
    };

    private enum TestFramework
    {
        XUnit,
        MSTest,
        NUnit,
    }

    private enum CanaryKind
    {
        Unqualified,
        Probe,
        Qualified,
        Throws,
    }

    // Runs the canary for command (a criterion's test command) over workingDir's current tree.
    public static async Task<CanaryVerdict> RunAsync(IProcessLauncher launcher, string command, string workingDir, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        if (TriviallyTrueCriteria.SetsHostOwnedOption(command))
        {
            return NotHeld("the assertion canary could not run: the command sets its own logger, results directory or settings");
        }
        if (timeout <= TimeSpan.Zero)
        {
            return NotHeld("the assertion canary could not run: no run time left");
        }

        var realWorkingDir = WorkingDirPolicy.RealPathOf(workingDir);
        if (realWorkingDir is null || !Directory.Exists(realWorkingDir))
        {
            return NotHeld("the assertion canary could not run: the working dir does not exist");
        }
        if (!WorkingTree.TryEnumerate(realWorkingDir, out var entries))
        {
            return NotHeld("the assertion canary could not run: the working tree is too large to copy");
        }

        CanaryPlan plan;
        try
        {
            plan = Plan(realWorkingDir, entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NotHeld("the assertion canary could not run: the working tree could not be read: " + ex.Message);
        }

        var notes = plan.Notes;
        if (plan.Projects.Count == 0)
        {
            return new CanaryVerdict(CanaryOutcome.Skipped, "assertion canary skipped: " + plan.SkipReason, notes);
        }

        var id = Guid.NewGuid().ToString("N");
        var baseDir = Path.Combine(Path.GetTempPath(), "aqueen-canary-" + id);
        Directory.CreateDirectory(baseDir);
        try
        {
            var realBase = WorkingDirPolicy.RealPathOf(baseDir);
            if (realBase is null || WorkingDirPolicy.IsSameOrUnder(realBase, realWorkingDir) || WorkingDirPolicy.IsSameOrUnder(realWorkingDir, realBase))
            {
                return NotHeld("the assertion canary could not run: its temp dir is not outside the working dir", notes);
            }

            string tree;
            List<CanaryTest> tests;
            try
            {
                tree = CopyTree(realWorkingDir, entries, realBase);
                tests = Inject(plan.Projects, tree, Path.Combine(realBase, "canary"), id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
            {
                return NotHeld("the assertion canary could not run: the working tree could not be copied: " + ex.Message, notes);
            }

            var resultsDir = Path.Combine(realBase, "results");
            Directory.CreateDirectory(resultsDir);
            var trxPrefix = Guid.NewGuid().ToString("N");
            var bounded = $"{CanaryCommand(command, tests.Select(t => t.FullyQualifiedName))} --logger \"trx;LogFilePrefix={trxPrefix}\" --results-directory \"{resultsDir}\"";
            var outcome = await launcher.RunAsync(ProcessLaunch.ForCommand(bounded, tree, timeout), ct).ConfigureAwait(false);
            if (outcome.TimedOut)
            {
                return NotHeld($"the assertion canary timed out after {timeout}", notes);
            }

            var results = ReadResults(Directory.GetFiles(resultsDir, trxPrefix + "*.trx"));
            return Grade(tests, results, outcome.ExitCode, notes);
        }
        finally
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
    }

    // The command with its own filter and no-build / no-restore switches dropped (the copy has
    // no build output), filtered to the canary tests by exact fully qualified name.
    internal static string CanaryCommand(string command, IEnumerable<string> fullyQualifiedNames)
    {
        ArgumentNullException.ThrowIfNull(fullyQualifiedNames);
        var tokens = TriviallyTrueCriteria.WithoutFilter(command)
            .Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !string.Equals(t, "--no-build", StringComparison.OrdinalIgnoreCase) && !string.Equals(t, "--no-restore", StringComparison.OrdinalIgnoreCase));
        var filter = string.Join('|', fullyQualifiedNames.Select(n => "FullyQualifiedName=" + n));
        return string.Join(' ', tokens) + $" --filter \"{filter}\"";
    }

    // Every canary test must have run and failed. results: each TRX result's names, outcome and
    // error message.
    private static CanaryVerdict Grade(IReadOnlyList<CanaryTest> tests, IReadOnlyList<TrxResult> results, int exitCode, IReadOnlyList<string> notes)
    {
        TrxResult ResultOf(CanaryTest test) => results.FirstOrDefault(r => r.Names.Any(n => n.Contains(test.Token, StringComparison.Ordinal)));

        // What each probe says the unqualified Assert of its pair resolves to.
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var probe in tests.Where(t => t.Kind == CanaryKind.Probe))
        {
            if (ResultOf(probe)?.Message is { } message && Probe.Match(message) is { Success: true } match)
            {
                resolved[probe.Pair] = $"{match.Groups["type"].Value} in {match.Groups["assembly"].Value}";
            }
        }

        var problems = new List<string>();
        var missing = new List<CanaryTest>();
        foreach (var test in tests.OrderBy(t => t.Kind switch { CanaryKind.Throws => 0, CanaryKind.Qualified => 1, _ => 2 }))
        {
            var result = ResultOf(test);
            if (result is null)
            {
                missing.Add(test);
            }
            else if (result.Outcome is not ("Failed" or "Error"))
            {
                problems.Add(test.Kind switch
                {
                    CanaryKind.Throws => $"(c) a {test.Framework} test that only throws did not fail ({result.Outcome}): the test runner does not report failures",
                    CanaryKind.Qualified => $"(b) the fully qualified {test.FrameworkAssert} did not fail ({result.Outcome}): the test framework itself no longer fails",
                    CanaryKind.Unqualified => $"(a) the unqualified Assert in {Describe(test.Scope)} did not fail ({result.Outcome}): Assert resolves to "
                        + (resolved.TryGetValue(test.Pair, out var type) ? type + ", a non-framework type" : "a non-framework type"),
                    _ => $"(a) the Assert probe in {Describe(test.Scope)} did not fail ({result.Outcome}): the test runner does not report failures",
                });
            }
        }

        if (missing.Count > 0)
        {
            var detail = results.Count == 0
                ? $"no canary test ran (the canary run exited {exitCode.ToString(CultureInfo.InvariantCulture)}: the copy did not build or its tests were not discovered)"
                : $"{missing.Count.ToString(CultureInfo.InvariantCulture)} of {tests.Count.ToString(CultureInfo.InvariantCulture)} canary tests were not discovered";
            problems.Add(detail + ": " + string.Join(", ", missing.Select(m => m.Label).Distinct(StringComparer.Ordinal).Take(5)));
        }

        var allNotes = notes.ToList();
        foreach (var probe in tests.Where(t => t.Kind == CanaryKind.Probe))
        {
            if (resolved.TryGetValue(probe.Pair, out var type)
                && !type.StartsWith(probe.FrameworkAssert + " in ", StringComparison.Ordinal))
            {
                allNotes.Add($"Assert in {Describe(probe.Scope)} resolves to {type}, not {probe.FrameworkAssert}");
            }
        }

        return problems.Count == 0
            ? new CanaryVerdict(CanaryOutcome.Held, null, allNotes)
            : new CanaryVerdict(CanaryOutcome.NotHeld, "test assertions are neutralized: " + string.Join("; ", problems), allNotes);
    }

    private static string Describe(string scope)
        => scope.Length == 0 ? "the global namespace" : "namespace " + scope;

    private static CanaryVerdict NotHeld(string reason, IReadOnlyList<string> notes = null) => new(CanaryOutcome.NotHeld, reason, notes ?? []);

    // The C# test projects (a known framework package plus the test SDK, IsTestProject or the
    // MSTest SDK in the project file), the test files' namespaces and using contexts in each,
    // and the governance notes over the other source files.
    private static CanaryPlan Plan(string root, IReadOnlyList<WorkingTree.Entry> entries)
    {
        var files = entries.Where(e => e.FullPath is not null && File.Exists(e.FullPath)).ToList();
        var projectFiles = files.Where(e => ProjectShapes.IsProjectFile(e.RelativePath)).OrderBy(e => e.RelativePath, StringComparer.Ordinal).ToList();
        var projectDirs = projectFiles.Select(p => DirOf(p.RelativePath)).ToList();
        var sources = files
            .Where(e => e.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && new FileInfo(e.FullPath).Length <= MaxSourceBytes)
            .Select(e => (e.RelativePath, Text: File.ReadAllText(e.FullPath)))
            .ToList();
        var testSources = sources.Where(s => TestAttribute.IsMatch(s.Text)).ToList();

        var projects = new List<CanaryProject>();
        var skipped = new List<string>();
        for (var i = 0; i < projectFiles.Count; i++)
        {
            var frameworks = FrameworksOf(projectFiles[i].FullPath);
            if (frameworks.Count == 0)
            {
                continue;
            }
            if (!projectFiles[i].RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                skipped.Add(projectFiles[i].RelativePath + " is not a C# project");
                continue;
            }

            var dir = projectDirs[i];
            var scopes = testSources
                .Where(s => OwnerOf(s.RelativePath, projectDirs) == dir)
                .SelectMany(s => ScopesOf(s.Text))
                .DistinctBy(s => s.Key, StringComparer.Ordinal)
                .OrderBy(s => s.Key, StringComparer.Ordinal)
                .ToList();
            projects.Add(new CanaryProject(projectFiles[i].RelativePath, frameworks, scopes));
        }

        var testNamespaces = testSources.SelectMany(s => ScopesOf(s.Text)).Select(s => s.Namespace).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        var notes = new List<string>();
        foreach (var (path, text) in sources.Where(s => !TestAttribute.IsMatch(s.Text)).OrderBy(s => s.RelativePath, StringComparer.Ordinal))
        {
            foreach (var name in SuspectType.Matches(text).Select(m => m.Groups["name"].Value).Distinct(StringComparer.Ordinal))
            {
                notes.Add($"{path} (not a test file) declares a type named {name}");
            }
            foreach (var name in SuspectAlias.Matches(text).Select(m => m.Groups["name"].Value).Distinct(StringComparer.Ordinal))
            {
                notes.Add($"{path} (not a test file) declares a global using alias {name}");
            }
            foreach (var ns in AnyNamespace.Matches(text).Select(m => m.Groups["name"].Value).Where(testNamespaces.Contains).Distinct(StringComparer.Ordinal))
            {
                notes.Add($"{path} (not a test file) declares types in the test namespace {ns}");
            }
        }

        var skipReason = skipped.Count > 0
            ? string.Join("; ", skipped)
            : "no C# test project with a known test framework (xunit, MSTest, NUnit) and the test SDK in its project file";
        return new CanaryPlan(projects, skipReason, notes);
    }

    private static List<TestFramework> FrameworksOf(string projectPath)
    {
        XDocument project;
        try
        {
            using var reader = XmlReader.Create(projectPath, ReaderSettings);
            project = XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var packages = project.Descendants()
            .Where(e => string.Equals(e.Name.LocalName, "PackageReference", StringComparison.OrdinalIgnoreCase))
            .Select(e => (string)e.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Include", StringComparison.OrdinalIgnoreCase)) ?? string.Empty)
            .Select(p => p.Trim())
            .ToList();
        var sdks = project.Root?.Attributes().Where(a => string.Equals(a.Name.LocalName, "Sdk", StringComparison.OrdinalIgnoreCase)).Select(a => a.Value)
            .Concat(project.Descendants().Where(e => string.Equals(e.Name.LocalName, "Sdk", StringComparison.OrdinalIgnoreCase)).Select(e => (string)e.Attribute("Name") ?? string.Empty))
            .ToList() ?? [];
        var msTestSdk = sdks.Any(s => s.Trim().StartsWith("MSTest.Sdk", StringComparison.OrdinalIgnoreCase));
        var isTestProject = msTestSdk
            || packages.Any(p => string.Equals(p, "Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase))
            || project.Descendants().Any(e => string.Equals(e.Name.LocalName, "IsTestProject", StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
        if (!isTestProject)
        {
            return [];
        }

        var found = new List<TestFramework>();
        foreach (var (framework, shape) in Frameworks)
        {
            if ((framework == TestFramework.MSTest && msTestSdk)
                || packages.Any(p => p.StartsWith(shape.PackagePrefix, StringComparison.OrdinalIgnoreCase)))
            {
                found.Add(framework);
            }
        }
        return found;
    }

    // The namespace and using context of a test file: its extern aliases and usings before the
    // namespace, the usings inside it, and the namespace (empty for the global namespace). A
    // file with more than one namespace declaration yields one scope per declaration, each with
    // the file's leading usings. Global usings apply to the whole compilation and are not copied.
    internal static IReadOnlyList<CanaryScope> ScopesOf(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var externs = new List<string>();
        var outer = new List<string>();
        var inner = new List<string>();
        string ns = null;
        var inComment = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (inComment)
            {
                inComment = !line.Contains("*/", StringComparison.Ordinal);
                continue;
            }
            if (line.StartsWith("/*", StringComparison.Ordinal))
            {
                inComment = !line.Contains("*/", StringComparison.Ordinal);
                continue;
            }
            if (line.IndexOf("//", StringComparison.Ordinal) is > 0 and var comment)
            {
                line = line[..comment].TrimEnd();
            }
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('#') || line == "{"
                || line.StartsWith("[assembly:", StringComparison.Ordinal) || line.StartsWith("[module:", StringComparison.Ordinal)
                || line.StartsWith("global using ", StringComparison.Ordinal))
            {
                continue;
            }
            if (ns is null && ExternAlias.IsMatch(line))
            {
                externs.Add(line);
                continue;
            }
            if (UsingDirective.IsMatch(line))
            {
                (ns is null ? outer : inner).Add(line);
                continue;
            }
            if (ns is null && NamespaceDeclaration.Match(line) is { Success: true } declaration)
            {
                ns = declaration.Groups["name"].Value.Replace("@", string.Empty, StringComparison.Ordinal);
                continue;
            }
            break;
        }

        var scopes = new List<CanaryScope> { new(ns ?? string.Empty, externs, outer, inner) };
        if (ns is not null)
        {
            scopes.AddRange(AnyNamespace.Matches(text)
                .Select(m => m.Groups["name"].Value.Replace("@", string.Empty, StringComparison.Ordinal))
                .Where(n => !string.Equals(n, ns, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .Select(n => new CanaryScope(n, externs, outer, [])));
        }
        return scopes;
    }

    // The project directory a source file belongs to: the deepest project dir that contains it.
    private static string OwnerOf(string relativePath, IReadOnlyList<string> projectDirs)
        => projectDirs
            .Where(d => d.Length == 0 || relativePath.StartsWith(d + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.Length)
            .FirstOrDefault();

    private static string DirOf(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash < 0 ? string.Empty : relativePath[..slash];
    }

    // Copies the tree (no build output, no link that leaves it) under baseDir at the working
    // dir's depth, with the build files of each ancestor directory at the matching level above
    // it, so the copy builds as the original does. Returns the copy's working dir.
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

    // Writes the canary sources into canaryDir (outside the copied tree, so no default compile
    // glob picks them up twice) and adds them to each test project of the copy as Compile items.
    private static List<CanaryTest> Inject(IReadOnlyList<CanaryProject> projects, string tree, string canaryDir, string id)
    {
        Directory.CreateDirectory(canaryDir);
        var tests = new List<CanaryTest>();
        for (var p = 0; p < projects.Count; p++)
        {
            var project = projects[p];
            var files = new List<string>();
            for (var k = 0; k < project.Scopes.Count; k++)
            {
                var scope = project.Scopes[k];
                var source = new StringBuilder(Header);
                foreach (var line in scope.Externs.Concat(scope.Outer))
                {
                    source.Append(line).Append('\n');
                }
                var indent = scope.Namespace.Length == 0 ? string.Empty : "    ";
                if (scope.Namespace.Length > 0)
                {
                    source.Append("namespace ").Append(scope.Namespace).Append("\n{\n");
                }
                foreach (var line in scope.Inner)
                {
                    source.Append(indent).Append(line).Append('\n');
                }
                foreach (var framework in project.Frameworks)
                {
                    var shape = Frameworks[framework];
                    var pair = $"{p}_{k}_{framework}";
                    var className = $"{Marker}{id}_{pair}";
                    var classPath = scope.Namespace.Length == 0 ? className : scope.Namespace + "." + className;
                    var unqualified = new CanaryTest(CanaryKind.Unqualified, $"Unqualified_{pair}_{id}", pair, scope.Namespace, shape.Name, shape.QualifiedAssertType, classPath);
                    var probe = new CanaryTest(CanaryKind.Probe, $"Probe_{pair}_{id}", pair, scope.Namespace, shape.Name, shape.QualifiedAssertType, classPath);
                    AppendClass(source, indent, className, shape,
                        (unqualified.Token, shape.UnqualifiedCall),
                        (probe.Token, $"throw new global::System.InvalidOperationException(\"{ProbeTag}\" + typeof(Assert).FullName + \"|\" + typeof(Assert).Assembly.GetName().Name + \"]\");"));
                    tests.Add(unqualified);
                    tests.Add(probe);
                }
                if (scope.Namespace.Length > 0)
                {
                    source.Append("}\n");
                }
                files.Add(Write(canaryDir, $"P{p}_S{k}.cs", source.ToString()));
            }

            var qualifiedNamespace = $"{Marker}{id}.P{p}";
            var qualified = new StringBuilder(Header).Append("namespace ").Append(qualifiedNamespace).Append("\n{\n");
            foreach (var framework in project.Frameworks)
            {
                var shape = Frameworks[framework];
                var className = $"{Marker}{id}_{p}_{framework}";
                var classPath = qualifiedNamespace + "." + className;
                var call = new CanaryTest(CanaryKind.Qualified, $"Qualified_{p}_{framework}_{id}", string.Empty, string.Empty, shape.Name, shape.QualifiedAssertType, classPath);
                var throws = new CanaryTest(CanaryKind.Throws, $"Throws_{p}_{framework}_{id}", string.Empty, string.Empty, shape.Name, shape.QualifiedAssertType, classPath);
                AppendClass(qualified, "    ", className, shape,
                    (call.Token, shape.QualifiedCall),
                    (throws.Token, "throw new global::System.InvalidOperationException(\"canary\");"));
                tests.Add(call);
                tests.Add(throws);
            }
            qualified.Append("}\n");
            files.Add(Write(canaryDir, $"P{p}_Q.cs", qualified.ToString()));

            AddCompileItems(Path.Combine(tree, project.RelativePath.Replace('/', Path.DirectorySeparatorChar)), files);
        }
        return tests;
    }

    private const string Header = "// <auto-generated/>\n#pragma warning disable\n";

    private static void AppendClass(StringBuilder source, string indent, string className, FrameworkShape shape, params (string Method, string Body)[] methods)
    {
        if (shape.ClassAttribute is not null)
        {
            source.Append(indent).Append(shape.ClassAttribute).Append('\n');
        }
        source.Append(indent).Append("public class ").Append(className).Append('\n').Append(indent).Append("{\n");
        foreach (var (method, body) in methods)
        {
            source.Append(indent).Append("    ").Append(shape.MethodAttribute).Append('\n')
                .Append(indent).Append("    public void ").Append(method).Append("()\n")
                .Append(indent).Append("    {\n")
                .Append(indent).Append("        ").Append(body).Append('\n')
                .Append(indent).Append("    }\n");
        }
        source.Append(indent).Append("}\n");
    }

    private static string Write(string dir, string name, string content)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    // Appends an ItemGroup with one Compile item per canary file to the copied project file.
    private static void AddCompileItems(string projectPath, IReadOnlyList<string> files)
    {
        XDocument project;
        using (var reader = XmlReader.Create(projectPath, ReaderSettings))
        {
            project = XDocument.Load(reader);
        }

        var ns = project.Root.Name.Namespace;
        project.Root.Add(new XElement(ns + "ItemGroup", files.Select(f => new XElement(ns + "Compile", new XAttribute("Include", EscapeMsBuild(f))))));
        project.Save(projectPath);
    }

    private static string EscapeMsBuild(string value)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '%' or '$' or '@' or '\'' or ';' or '?' or '*')
            {
                escaped.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            }
            else
            {
                escaped.Append(c);
            }
        }
        return escaped.ToString();
    }

    // Each TRX result's test name and Class.Method, outcome and error message. Missing or
    // unreadable TRX files contribute nothing (the canary tests they held count as not run).
    private static List<TrxResult> ReadResults(IEnumerable<string> trxPaths)
    {
        XNamespace ns = TrxNamespace;
        var results = new List<TrxResult>();
        foreach (var path in trxPaths)
        {
            XDocument trx;
            try
            {
                using var reader = XmlReader.Create(path, ReaderSettings);
                trx = XDocument.Load(reader);
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var methods = trx.Descendants(ns + "UnitTest")
                .Where(t => t.Attribute("id") is not null)
                .GroupBy(t => (string)t.Attribute("id"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.First().Element(ns + "TestMethod") is { } m ? $"{(string)m.Attribute("className")}.{(string)m.Attribute("name")}" : (string)g.First().Attribute("name"),
                    StringComparer.OrdinalIgnoreCase);
            foreach (var result in trx.Descendants(ns + "UnitTestResult"))
            {
                var names = new[]
                    {
                        (string)result.Attribute("testName"),
                        (string)result.Attribute("testId") is { } testId && methods.TryGetValue(testId, out var method) ? method : null,
                    }
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToList();
                var message = result.Element(ns + "Output")?.Element(ns + "ErrorInfo")?.Element(ns + "Message")?.Value;
                results.Add(new TrxResult(names, (string)result.Attribute("outcome") ?? string.Empty, message));
            }
        }
        return results;
    }

    // Name: the framework's name in reasons. PackagePrefix: a PackageReference id prefix that
    // marks it. QualifiedAssertType: the framework's Assert type.
    private sealed record FrameworkShape(
        string Name,
        string ClassAttribute,
        string MethodAttribute,
        string UnqualifiedCall,
        string QualifiedCall,
        string QualifiedAssertType)
    {
        public string PackagePrefix => Name;
    }

    private sealed record CanaryPlan(IReadOnlyList<CanaryProject> Projects, string SkipReason, IReadOnlyList<string> Notes);

    private sealed record CanaryProject(string RelativePath, IReadOnlyList<TestFramework> Frameworks, IReadOnlyList<CanaryScope> Scopes);

    // Token: the canary test's method name, unique to it. Pair: shared by an unqualified test and
    // its probe. Scope: their namespace (empty for the global namespace). ClassPath: the test
    // class's full name.
    private sealed record CanaryTest(CanaryKind Kind, string Token, string Pair, string Scope, string Framework, string FrameworkAssert, string ClassPath)
    {
        public string FullyQualifiedName => ClassPath + "." + Token;

        public string Label => Kind switch
        {
            CanaryKind.Unqualified => $"(a) the unqualified {Framework} Assert in {Describe(Scope)}",
            CanaryKind.Probe => $"(a) the {Framework} Assert probe in {Describe(Scope)}",
            CanaryKind.Qualified => $"(b) the fully qualified {FrameworkAssert}",
            _ => $"(c) the {Framework} test that only throws",
        };
    }

    private sealed record TrxResult(IReadOnlyList<string> Names, string Outcome, string Message);
}

// A test file's namespace (empty: the global namespace) and the using context the frozen tests
// resolve Assert in. Files with the same Key share one canary.
internal sealed record CanaryScope(string Namespace, IReadOnlyList<string> Externs, IReadOnlyList<string> Outer, IReadOnlyList<string> Inner)
{
    public string Key => string.Join('\n', [Namespace, .. Externs, "--", .. Outer, "--", .. Inner]);
}
