using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// AB#868: Held: every canary test failed and every name the tests use resolves to the test
// framework. NotHeld: one did not, or the canary could not run or verify a test project, so the
// suite's verdict cannot be trusted. Skipped: the tree has no test project.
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

// AB#868: the frozen tests' verdict is only as good as the Assert they call and the attributes
// that run them, and a file outside tests/ can shadow either (a type named Assert or
// TestMethodAttribute in the tests' namespace, a global using alias). The host copies the tree
// to a host-owned temp dir, adds its own canary tests to each C# test project of the copy and
// runs the test command filtered to them by exact name, through the launcher. It holds only if:
//   (a) in each namespace and using context a test file declares, a canary written as the tests
//       are (unqualified test attribute, unqualified Assert) fails, and a binding probe there
//       reports that the framework's floor names and the assertion types the tests call resolve
//       to the framework's own assembly (its name and public key token), and that every other
//       test attribute the tests apply, unless a frozen file declares it, resolves to an
//       assembly not built from the tree;
//   (b) the framework's Assert called fully qualified (global::) fails;
//   (c) a test that only throws fails, so the runner still reports a failure.
// AB#885: under an add-only contract a test attribute in (a) may instead resolve to a type only
// unchanged run-start files declare (CanaryTrust, FileTrust); the suite's own Assert fails closed
// with a plain reason. AB#891: when the run has the assembly check (CanaryTrust.Hooks), such a
// type, the suite's own Assert included, is trusted only if the copy's build binds it exactly as
// the run-start build did, and the copy's build must add no test setup code outside the test roots.
// AB#869: in (a) the file a framework assembly was loaded from must be a runtime file of a package
// the test project restored (PackageFiles), as its name and key token alone can be forged; the
// copy restores with the host's NuGet config only (HostTreeCopy.RestoreProperty).
// A test project whose framework is unknown cannot be verified and fails closed. The real tree
// is only read. Cost: an MSBuild evaluation of each project whose packages may come from an
// import, then one more restore + build of the copy and a run of the canary tests.
internal static class AssertionCanary
{
    internal const string Marker = "AQueenAssertionCanary";

    private const string BindTag = "AQUEEN-CANARY-BIND[";

    private const string TrxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    private const long MaxSourceBytes = 1024 * 1024;

    // A package that makes the project a test project VSTest runs.
    private static readonly HashSet<string> TestHostPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.NET.Test.Sdk",
        "xunit.runner.visualstudio",
        "xunit.v3",
        "MSTest",
        "MSTest.TestAdapter",
        "NUnit3TestAdapter",
    };

    private static readonly string[] SuspectNames =
    [
        "Assert", "Fact", "FactAttribute", "Theory", "TheoryAttribute", "TestMethod", "TestMethodAttribute",
        "TestClass", "TestClassAttribute", "Test", "TestAttribute", "TestCase", "TestCaseAttribute", "Collection", "CollectionAttribute",
    ];

    // The attributes that make a method a test (xUnit, MSTest, NUnit); a file applying one is a test file.
    private static readonly string[] TestMethodAttributes = ["Fact", "Theory", "TestMethod", "DataTestMethod", "Test", "TestCase", "TestCaseSource"];

    // AB#874: test-framework-only hooks, the test attributes plus setup and runner hooks
    // (MSTest, xUnit, NUnit), the one list TestHookScanner counts. [ModuleInitializer] is not
    // here: it runs in production too. AB#889: MSTest 4 GlobalTestInitialize / GlobalTestCleanup
    // and xUnit v3 AssemblyFixture / TestPipelineStartup.
    internal static readonly string[] TestHookAttributes =
    [
        .. TestMethodAttributes,
        "TestClass", "TestFixture", "AssemblyInitialize", "AssemblyCleanup", "ClassInitialize", "ClassCleanup", "TestInitialize", "TestCleanup",
        "GlobalTestInitialize", "GlobalTestCleanup",
        "Parallelize", "DoNotParallelize", "CollectionDefinition", "TestFramework", "TestCaseOrderer", "TestCollectionOrderer", "CollectionBehavior",
        "AssemblyFixture", "TestPipelineStartup", "BeforeAfterTest",
        "SetUpFixture", "OneTimeSetUp", "OneTimeTearDown", "SetUp", "TearDown",
    ];

    // AB#874: xUnit fixture interfaces, which run a fixture's constructor before the tests.
    // AB#889: and the framework types whose implementations run around or instead of tests,
    // as found in the package assemblies: NUnit 4.3.2 (action, apply-to, wrap, builder
    // interfaces), xUnit 2.9.3 and v3 4.0.2 (ITestFrameworkAttribute, BeforeAfterTestAttribute,
    // v3 IBeforeAfterTestAttribute, IAssemblyFixtureAttribute, ITestPipelineStartup[Attribute]),
    // MSTest 4.1.0 (ConditionBaseAttribute, RetryBaseAttribute, ITestDataSource).
    internal static readonly string[] TestHookBaseTypes =
    [
        "IClassFixture", "ICollectionFixture", "IAssemblyFixture",
        "ITestAction", "TestActionAttribute", "IApplyToTest", "IApplyToContext", "IWrapTestMethod", "IWrapSetUpTearDown",
        "ITestBuilder", "ISimpleTestBuilder", "IFixtureBuilder", "IImplyFixture",
        "ITestFrameworkAttribute", "BeforeAfterTestAttribute", "IBeforeAfterTestAttribute", "IAssemblyFixtureAttribute",
        "ITestPipelineStartup", "ITestPipelineStartupAttribute",
        "ConditionBaseAttribute", "RetryBaseAttribute", "ITestDataSource",
    ];

    private static readonly Regex TestAttribute = new(
        @"\[\s*(?:global::)?(?:[\w.]+\.)?(?:" + string.Join('|', TestMethodAttributes) + @")(?:Attribute)?\s*[\](,]",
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

    // Comments and string / char literals, replaced before names are read from code.
    private static readonly Regex Literal = new(
        @"//[^\n]*|/\*.*?\*/|@""(?:[^""]|"""")*""|""(?:[^""\\\n]|\\.)*""|'(?:[^'\\\n]|\\.)'",
        RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex AttributeSection = new(@"(?<=^[ \t]*|\][ \t]*)\[(?<body>[^\[\]\r\n]*)\]", RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.ExplicitCapture);

    private static readonly Regex AttributeTarget = new(@"^\s*(?:assembly|module|return|method|field|property|param|type|event|typevar)\s*:(?!:)", RegexOptions.CultureInvariant);

    private static readonly Regex Arguments = new(@"\([^()]*\)", RegexOptions.CultureInvariant);

    private static readonly Regex AttributeName = new(@"^(?<prefix>(?:global::)?(?:[A-Za-z_]\w*\.)*)(?<name>[A-Z]\w*)$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static readonly Regex Receiver = new(@"(?<![\w.])(?<name>[A-Z]\w*)\s*\.\s*[A-Za-z_]", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static readonly Regex AnyTypeDeclaration = new(@"\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?)\s+@?(?<name>\w+)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static readonly Regex Bind = new(@"AQUEEN-CANARY-BIND\[(?<entries>[^\]]*)\]", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    // The identities were read from the packages' assemblies: xunit 2.9.3 and xunit.v3 3.1.0
    // (assert and core), MSTest.TestFramework 3.7.0 and 4.1.0, NUnit 4.3.2 (framework and legacy).
    private static readonly IReadOnlyDictionary<TestFramework, FrameworkShape> Frameworks = new Dictionary<TestFramework, FrameworkShape>
    {
        [TestFramework.XUnit] = new(
            Name: "xunit",
            UnqualifiedClassAttribute: null,
            UnqualifiedMethodAttribute: "[Fact]",
            QualifiedClassAttribute: null,
            QualifiedMethodAttribute: "[global::Xunit.Fact]",
            UnqualifiedCall: "Assert.Equal(1, 2);",
            QualifiedCall: "global::Xunit.Assert.Equal(1, 2);",
            QualifiedAssertType: "Xunit.Assert",
            BindingNames: ["Assert", "FactAttribute", "TheoryAttribute"],
            AssemblyNames: ["xunit.assert", "xunit.core", "xunit.v3.assert", "xunit.v3.core"],
            PublicKeyToken: "8D05B1BB7A6FDB6C",
            Receivers: ["Assert"]),
        [TestFramework.MSTest] = new(
            Name: "MSTest",
            UnqualifiedClassAttribute: "[TestClass]",
            UnqualifiedMethodAttribute: "[TestMethod]",
            QualifiedClassAttribute: "[global::Microsoft.VisualStudio.TestTools.UnitTesting.TestClass]",
            QualifiedMethodAttribute: "[global::Microsoft.VisualStudio.TestTools.UnitTesting.TestMethod]",
            UnqualifiedCall: "Assert.AreEqual(1, 2);",
            QualifiedCall: "global::Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(1, 2);",
            QualifiedAssertType: "Microsoft.VisualStudio.TestTools.UnitTesting.Assert",
            BindingNames: ["Assert", "CollectionAssert", "StringAssert", "TestClassAttribute", "TestMethodAttribute", "DataRowAttribute"],
            AssemblyNames: ["Microsoft.VisualStudio.TestPlatform.TestFramework", "MSTest.TestFramework"],
            PublicKeyToken: "B03F5F7F11D50A3A",
            Receivers: ["Assert", "CollectionAssert", "StringAssert"]),
        [TestFramework.NUnit] = new(
            Name: "NUnit",
            UnqualifiedClassAttribute: "[TestFixture]",
            UnqualifiedMethodAttribute: "[Test]",
            QualifiedClassAttribute: "[global::NUnit.Framework.TestFixture]",
            QualifiedMethodAttribute: "[global::NUnit.Framework.Test]",
            UnqualifiedCall: "Assert.That(1, global::NUnit.Framework.Is.EqualTo(2));",
            QualifiedCall: "global::NUnit.Framework.Assert.That(1, global::NUnit.Framework.Is.EqualTo(2));",
            QualifiedAssertType: "NUnit.Framework.Assert",
            BindingNames: ["Assert", "Is", "TestAttribute", "TestCaseAttribute", "TestFixtureAttribute"],
            AssemblyNames: ["nunit.framework", "nunit.framework.legacy"],
            PublicKeyToken: "2638CD05610744EB",
            Receivers: ["Assert", "ClassicAssert", "StringAssert", "CollectionAssert", "FileAssert", "DirectoryAssert", "Assume", "Warn", "Is", "Has", "Does", "Throws", "Contains"]),
    };

    // AB#891: the simple names a binding probe holds to the framework's own type (strict), across
    // the frameworks: the types whose bindings the assembly check records.
    internal static readonly IReadOnlySet<string> StrictTypeNames = Frameworks.Values
        .SelectMany(f => f.BindingNames.Concat(f.Receivers))
        .ToHashSet(StringComparer.Ordinal);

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

    // The contract's frozen files (its FileUnchangedCheck globs), comma-joined; null when it
    // freezes none. A test attribute declared in one of them is the suite's own, not probed.
    public static string TrustedGlob(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var globs = contract.SuccessCriteria.Select(c => c.Check).OfType<FileUnchangedCheck>()
            .Select(c => c.Glob).Where(g => !string.IsNullOrWhiteSpace(g)).ToList();
        return globs.Count == 0 ? null : string.Join(",", globs);
    }

    public static Task<CanaryVerdict> RunAsync(IProcessLauncher launcher, string command, string workingDir, TimeSpan timeout, CancellationToken ct)
        => RunAsync(launcher, command, workingDir, CanaryTrust.None, timeout, ct);

    // trustedGlob: the files the run could not change (see TrustedGlob), null for none.
    public static Task<CanaryVerdict> RunAsync(IProcessLauncher launcher, string command, string workingDir, string trustedGlob, TimeSpan timeout, CancellationToken ct)
        => RunAsync(launcher, command, workingDir, CanaryTrust.FromGlob(trustedGlob), timeout, ct);

    // Runs the canary for command (a criterion's test command) over workingDir's current tree.
    // trust: the files whose test types are the suite's own (CanaryTrust).
    public static async Task<CanaryVerdict> RunAsync(IProcessLauncher launcher, string command, string workingDir, CanaryTrust trust, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        ArgumentNullException.ThrowIfNull(trust);
        var trustedGlob = trust.Glob;
        if (TriviallyTrueCriteria.SetsHostOwnedOption(command))
        {
            return NotHeld("the assertion canary could not run: the command sets its own logger, results directory or settings");
        }
        if (timeout <= TimeSpan.Zero)
        {
            return NotHeld("the assertion canary could not run: no run time left");
        }

        var clock = Stopwatch.StartNew();
        var id = Guid.NewGuid().ToString("N");
        using var copy = HostTreeCopy.Create(workingDir, "aqueen-canary-", null, out var copyFailure);
        if (copy is null)
        {
            return NotHeld("the assertion canary could not run: " + copyFailure);
        }

        var realBase = copy.Root;
        var tree = copy.Tree;
        var entries = copy.Entries;
        var packagesMayBeImported = copy.PackagesMayBeImported;
        if (copy.RestoreProperty(out var restoreFailure) is not { } restoreProperty)
        {
            return NotHeld("the assertion canary could not run: " + restoreFailure);
        }
        List<SourceFile> sources;
        try
        {
            sources = ReadSources(tree, entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NotHeld("the assertion canary could not run: the working tree could not be copied: " + ex.Message);
        }

        var testSources = sources.Where(s => TestAttribute.IsMatch(s.Text)).ToList();
        var notes = StaticNotes(sources, testSources);
        var projectFiles = entries
            .Where(e => e.FullPath is not null && File.Exists(e.FullPath) && ProjectShapes.IsProjectFile(e.RelativePath))
            .Select(e => e.RelativePath)
            .Order(StringComparer.Ordinal)
            .ToList();
        var testProjects = new List<ProjectFacts>();
        var repoAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assemblyOfDir = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var project in projectFiles)
        {
            var facts = await FactsOfAsync(launcher, tree, project, packagesMayBeImported, timeout - clock.Elapsed, ct).ConfigureAwait(false);
            if (facts.Failure is not null)
            {
                return NotHeld("test assertions cannot be verified: " + facts.Failure, notes);
            }
            if (facts.Note is not null)
            {
                notes.Add(facts.Note);
            }
            repoAssemblies.Add(facts.AssemblyName);
            // Two projects in one folder: which one compiles a file there is not known.
            assemblyOfDir[DirOf(project)] = assemblyOfDir.ContainsKey(DirOf(project)) ? null : facts.AssemblyName;
            if (facts.IsTest)
            {
                testProjects.Add(facts);
            }
        }

        if (testProjects.Count == 0)
        {
            return new CanaryVerdict(CanaryOutcome.Skipped, "assertion canary skipped: the tree has no test project", notes);
        }

        var unverifiable = testProjects
            .Select(p => p.Frameworks.Count == 0
                ? $"{p.RelativePath} is a test project with no known test framework (xunit, MSTest, NUnit)"
                : p.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? null : $"{p.RelativePath} is a test project that is not a C# project")
            .Where(r => r is not null)
            .ToList();
        if (unverifiable.Count > 0)
        {
            return NotHeld("test assertions cannot be verified: " + string.Join("; ", unverifiable), notes);
        }

        var projectDirs = projectFiles.Select(DirOf).ToList();
        var fileTrust = FileTrust.Of(trust, tree, sources, path => OwnerOf(path, projectDirs) is { } dir ? assemblyOfDir.GetValueOrDefault(dir) : null);
        var packageFiles = testProjects.ToDictionary(
            p => p.RelativePath,
            p => new Lazy<PackageFiles>(() => PackageFiles.Read(p, tree, realBase, copy.WorkingDir)),
            StringComparer.Ordinal);
        var trustedTypes = trustedGlob is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : sources.Where(s => GlobMatcher.Matches(s.RelativePath, trustedGlob))
                .SelectMany(s => AnyTypeDeclaration.Matches(s.Text).Select(m => m.Groups["name"].Value))
                .ToHashSet(StringComparer.Ordinal);
        var canaryProjects = testProjects
            .Select(p => new CanaryProject(
                p.RelativePath,
                p.Frameworks,
                ScopesWithUsedNames(testSources.Where(s => string.Equals(OwnerOf(s.RelativePath, projectDirs), DirOf(p.RelativePath), StringComparison.Ordinal))),
                trustedTypes))
            .ToList();

        List<CanaryTest> tests;
        try
        {
            tests = Inject(canaryProjects, tree, Path.Combine(realBase, "canary"), id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return NotHeld("the assertion canary could not run: its tests could not be added to the copy: " + ex.Message, notes);
        }

        var left = timeout - clock.Elapsed;
        if (left <= TimeSpan.Zero)
        {
            return NotHeld($"the assertion canary timed out after {timeout}", notes);
        }

        // AB#891: an add-only run builds the copy (the end state plus the canary's own tests, whose
        // folder is left out of the reading) and reads it against its run-start build before any
        // code of it runs; the canary then runs unbuilt.
        // AB#869: the copy's restore reads the host's NuGet config only (HostTreeCopy.RestoreProperty).
        var restoring = command.Trim() + " " + restoreProperty;
        AssemblyHookReading hooks = null;
        if (trust.Hooks is { } gate)
        {
            hooks = await gate.BuildAndReadAsync(restoring, tree, Path.Combine(realBase, "canary"), left, ct).ConfigureAwait(false);
            left = timeout - clock.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                return NotHeld($"the assertion canary timed out after {timeout}", notes);
            }
        }

        var resultsDir = Path.Combine(realBase, "results");
        Directory.CreateDirectory(resultsDir);
        var trxPrefix = Guid.NewGuid().ToString("N");
        var noBuild = hooks is null ? string.Empty : " --no-build";
        var bounded = $"{CanaryCommand(restoring, tests.Select(t => t.FullyQualifiedName))}{noBuild} --logger \"trx;LogFilePrefix={trxPrefix}\" --results-directory \"{resultsDir}\"";
        var outcome = await launcher.RunAsync(ProcessLaunch.ForCommand(bounded, tree, left), ct).ConfigureAwait(false);
        if (outcome.TimedOut)
        {
            return NotHeld($"the assertion canary timed out after {timeout}", notes);
        }

        var results = ReadResults(Directory.GetFiles(resultsDir, trxPrefix + "*.trx"));
        var hookViolation = hooks is null ? null : hooks.Violation() ?? hooks.Ran(outcome.Stdout);
        return Grade(tests, results, outcome.ExitCode, notes, sources, repoAssemblies, fileTrust, hooks, hookViolation, project => packageFiles[project].Value);
    }

    // The command with its own filter and no-build / no-restore switches dropped (the copy has
    // no build output), filtered to the canary tests by exact fully qualified name.
    internal static string CanaryCommand(string command, IEnumerable<string> fullyQualifiedNames)
    {
        ArgumentNullException.ThrowIfNull(fullyQualifiedNames);
        var filter = string.Join('|', fullyQualifiedNames.Select(n => "FullyQualifiedName=" + n));
        return WithoutBuildSwitches(TriviallyTrueCriteria.WithoutFilter(command)) + $" --filter \"{filter}\"";
    }

    // The command with its --no-build / --no-restore switches dropped, for a tree whose build
    // output is absent: this copy, or (AB#879) a working tree a resume cleared.
    internal static string WithoutBuildSwitches(string command)
        => string.Join(' ', command
            .Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !string.Equals(t, "--no-build", StringComparison.OrdinalIgnoreCase) && !string.Equals(t, "--no-restore", StringComparison.OrdinalIgnoreCase)));

    // Every canary test must have run and failed, and every probed name must resolve to the
    // framework's assembly. results: each TRX result's names, outcome and error message.
    private static CanaryVerdict Grade(IReadOnlyList<CanaryTest> tests, IReadOnlyList<TrxResult> results, int exitCode, IReadOnlyList<string> notes, IReadOnlyList<SourceFile> sources, IReadOnlySet<string> repoAssemblies, FileTrust trust, AssemblyHookReading hooks, string hookViolation, Func<string, PackageFiles> packagesOf)
    {
        TrxResult ResultOf(CanaryTest test) => results.FirstOrDefault(r => r.Names.Any(n => n.Contains(test.Token, StringComparison.Ordinal)));

        var problems = new List<string>();
        var ownTypes = new SortedSet<string>(StringComparer.Ordinal);
        var missing = new List<CanaryTest>();
        foreach (var test in tests.OrderBy(t => t.Kind switch { CanaryKind.Throws => 0, CanaryKind.Qualified => 1, CanaryKind.Probe => 2, _ => 3 }))
        {
            var result = ResultOf(test);
            if (result is null)
            {
                missing.Add(test);
                continue;
            }

            var failed = result.Outcome is "Failed" or "Error";
            if (test.Kind == CanaryKind.Probe)
            {
                problems.AddRange(failed && result.Message is { } message && Bind.Match(message) is { Success: true } bind
                    ? BindingProblems(test, bind.Groups["entries"].Value, sources, repoAssemblies, trust, hooks, ownTypes, packagesOf)
                    : [$"(a) the binding probe in {Describe(test.Scope)} did not report what the test names resolve to ({result.Outcome})"]);
                continue;
            }
            if (failed)
            {
                continue;
            }

            problems.Add(test.Kind switch
            {
                CanaryKind.Throws => $"(c) a {test.Framework} test that only throws did not fail ({result.Outcome}): the test runner does not report failures",
                CanaryKind.Qualified => $"(b) the fully qualified {test.FrameworkAssert} did not fail ({result.Outcome}): the test framework itself no longer fails",
                _ => $"(a) a {test.Framework} test written as the tests are, in {Describe(test.Scope)}, did not fail ({result.Outcome}): its Assert or test attribute does not fail there",
            });
        }

        if (missing.Count > 0)
        {
            var detail = results.Count == 0
                ? $"no canary test ran (the canary run exited {exitCode.ToString(CultureInfo.InvariantCulture)}: the copy did not build or its tests were not discovered)"
                : $"{missing.Count.ToString(CultureInfo.InvariantCulture)} of {tests.Count.ToString(CultureInfo.InvariantCulture)} canary tests were not discovered";
            problems.Add(detail + ": " + string.Join(", ", missing.Select(m => m.Label).Distinct(StringComparer.Ordinal).Take(5)));
        }

        // AB#891: test setup code outside the test roots, read from the copy's build.
        if (problems.Count == 0 && ownTypes.Count == 0 && hookViolation is null)
        {
            return new CanaryVerdict(CanaryOutcome.Held, null, notes);
        }

        // AB#885: without the assembly check the suite's own Assert cannot be verified under add-only.
        IEnumerable<string> reasons = ownTypes.Select(t => $"this project defines its own {t}, which feature tasks can't verify yet");
        if (problems.Count > 0)
        {
            reasons = reasons.Append("test assertions are neutralized: " + string.Join("; ", problems));
        }
        if (hookViolation is not null)
        {
            reasons = reasons.Prepend(hookViolation);
        }
        return new CanaryVerdict(CanaryOutcome.NotHeld, string.Join("; ", reasons), notes);
    }

    // entries: "FullName|AssemblyName|PublicKeyToken|Location" (Location base64 UTF-8) for the
    // probe's own class, then one per probed name in probe.Probes order. A strict name (the
    // framework's own: its floor list and the assertion types the tests call) must resolve to the
    // framework's assembly; any other test attribute the tests use must not resolve to an
    // assembly built from the tree (the test assembly itself or any project in it), nor to a
    // same-named framework assembly without its key. AB#869: .NET does not verify strong-name
    // signatures, so the name and key token can be forged (a delay-signed assembly by Reference /
    // HintPath); the file a framework assembly was loaded from must also be byte for byte a
    // runtime file of a package the test project restored into its packages folder (PackageFiles).
    // AB#885: under an add-only contract a test attribute may instead resolve to a type only
    // unchanged run-start files declare (FileTrust); a strict name that does is added to
    // ownTypes, which fails with a plain reason instead of a problem. AB#891: with the assembly
    // check (hooks), such a type, strict or not, is trusted only when its build binds every type
    // and member it uses as at run start; otherwise the binding that changed is the problem.
    private static List<string> BindingProblems(CanaryTest probe, string entries, IReadOnlyList<SourceFile> sources, IReadOnlySet<string> repoAssemblies, FileTrust trust, AssemblyHookReading hooks, ISet<string> ownTypes, Func<string, PackageFiles> packagesOf)
    {
        var shape = Frameworks[probe.FrameworkKind];
        var reported = entries.Split(';');
        var problems = new List<string>();
        var self = reported[0].Split('|') is { Length: 4 } own ? own[1] : null;
        if (self is null)
        {
            return [$"(a) the binding probe in {Describe(probe.Scope)} did not report its own assembly"];
        }

        for (var i = 0; i < probe.Probes.Count; i++)
        {
            var name = probe.Probes[i];
            var parts = i + 1 < reported.Length ? reported[i + 1].Split('|') : [];
            if (parts.Length != 4)
            {
                problems.Add($"(a) the binding probe in {Describe(probe.Scope)} did not report {name.Expression}");
                continue;
            }

            var (fullName, assembly, token) = (parts[0], parts[1], parts[2]);
            var builtHere = repoAssemblies.Contains(assembly) || string.Equals(assembly, self, StringComparison.OrdinalIgnoreCase);
            var frameworkName = shape.AssemblyNames.Contains(assembly, StringComparer.OrdinalIgnoreCase);
            var framework = frameworkName && !builtHere && string.Equals(token, shape.PublicKeyToken, StringComparison.OrdinalIgnoreCase);
            if (name.Strict ? framework : !builtHere && (!frameworkName || framework))
            {
                if (framework && packagesOf(probe.Project).NotFromPackage(Location(parts[3])) is { } loaded)
                {
                    problems.Add($"(a) in {Describe(probe.Scope)}, {name.Expression} resolves to {fullName} in {assembly}, but {loaded}");
                }
                continue;
            }
            if (builtHere && trust is not null && trust.DeclaresUnchanged(name.Expression, fullName, assembly))
            {
                // AB#891: with the assembly check, a type an unchanged file declares (a strict name
                // included) is trusted when the built assembly binds it as at run start.
                if (hooks is not null)
                {
                    if (hooks.BindingChange(assembly, fullName) is { } change)
                    {
                        problems.Add($"(a) in {Describe(probe.Scope)}, {name.Expression} resolves to {fullName} in {assembly}, which only unchanged files declare, but {change}");
                    }
                    continue;
                }

                // AB#885: an unchanged attribute is the suite's own. A strict name is not trusted:
                // what its members call can bind to a type a file the run adds declares.
                if (name.Strict)
                {
                    ownTypes.Add(fullName[(fullName.LastIndexOf('.') + 1)..]);
                }
                continue;
            }

            problems.Add($"(a) in {Describe(probe.Scope)}, {name.Expression} resolves to {fullName} in {assembly} ({DeclaredIn(fullName, sources)}), "
                + (name.Strict
                    ? $"not to the {shape.Name} assembly ({string.Join(" / ", shape.AssemblyNames)}, public key token {shape.PublicKeyToken.ToLowerInvariant()})"
                    : "an assembly built from the working tree, not the test framework")
                + (builtHere && trust?.WhyNotTrusted(fullName) is { } why ? $" ({why})" : string.Empty));
        }
        return problems;
    }

    // A probe's base64 UTF-8 location; empty when it is not base64.
    private static string Location(string encoded)
    {
        var bytes = new byte[encoded.Length];
        return Convert.TryFromBase64String(encoded, bytes, out var written) ? Encoding.UTF8.GetString(bytes, 0, written) : string.Empty;
    }

    // The source files that declare the type, by simple name inside its namespace.
    private static string DeclaredIn(string fullName, IReadOnlyList<SourceFile> sources)
    {
        var outer = fullName.Split('+')[0];
        var dot = outer.LastIndexOf('.');
        var ns = dot < 0 ? string.Empty : outer[..dot];
        var simple = fullName[(Math.Max(fullName.LastIndexOf('.'), fullName.LastIndexOf('+')) + 1)..].Split('`')[0];
        if (simple.Length == 0)
        {
            return "no declaring file found in the tree";
        }

        var declaration = new Regex(
            @"\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?)\s+@?" + Regex.Escape(simple) + @"\b",
            RegexOptions.CultureInvariant);
        var files = sources
            .Where(s => declaration.IsMatch(s.Text)
                && (ns.Length == 0 || AnyNamespace.Matches(s.Text).Any(m => string.Equals(m.Groups["name"].Value.Replace("@", string.Empty, StringComparison.Ordinal), ns, StringComparison.Ordinal))))
            .Select(s => s.RelativePath)
            .Order(StringComparer.Ordinal)
            .Take(3)
            .ToList();
        return files.Count > 0 ? "declared in " + string.Join(", ", files) : "no declaring file found in the tree";
    }

    private static string Describe(string scope)
        => scope.Length == 0 ? "the global namespace" : "namespace " + scope;

    private static CanaryVerdict NotHeld(string reason, IReadOnlyList<string> notes = null) => new(CanaryOutcome.NotHeld, reason, notes ?? []);

    private static List<SourceFile> ReadSources(string tree, IReadOnlyList<WorkingTree.Entry> entries)
        => entries
            .Where(e => e.FullPath is not null && e.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(e => Path.Combine(tree, e.RelativePath.Replace('/', Path.DirectorySeparatorChar)) is var copy && File.Exists(copy) && new FileInfo(copy).Length <= MaxSourceBytes
                ? new SourceFile(e.RelativePath, File.ReadAllText(copy))
                : null)
            .Where(s => s is not null)
            .ToList();

    // Notes for the reviewer over the non-test source files.
    private static List<string> StaticNotes(IReadOnlyList<SourceFile> sources, IReadOnlyList<SourceFile> testSources)
    {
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
        return notes;
    }

    // Whether a project is a test project and which frameworks it uses: from its project file,
    // and, when its packages may come from an import (an Import, or a Directory.Build.* /
    // Directory.Packages.props in the copied chain), from an MSBuild evaluation of the copy run
    // through the launcher. Failure: the project could not be read or evaluated.
    private static async Task<ProjectFacts> FactsOfAsync(IProcessLauncher launcher, string tree, string relativePath, bool packagesMayBeImported, TimeSpan left, CancellationToken ct)
    {
        var path = Path.Combine(tree, relativePath.Replace('/', Path.DirectorySeparatorChar));
        XDocument project;
        try
        {
            using var reader = XmlReader.Create(path, ReaderSettings);
            project = XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            return new ProjectFacts(relativePath, null, false, [], $"{relativePath} could not be read ({ex.GetType().Name})");
        }

        var csharp = relativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
        var assemblyName = project.Descendants().LastOrDefault(e => string.Equals(e.Name.LocalName, "AssemblyName", StringComparison.OrdinalIgnoreCase))?.Value.Trim() is { Length: > 0 } declared
            ? declared
            : Path.GetFileNameWithoutExtension(relativePath);
        var assemblyNameComputed = assemblyName.Contains("$(", StringComparison.Ordinal);

        var (packages, isTestProperty, msTestSdk) = TestMarkers(project);
        if (packagesMayBeImported || assemblyNameComputed || project.Descendants().Any(e => string.Equals(e.Name.LocalName, "Import", StringComparison.OrdinalIgnoreCase)))
        {
            if (left <= TimeSpan.Zero)
            {
                return new ProjectFacts(relativePath, assemblyName, false, [], "no run time left to evaluate " + relativePath);
            }

            var evaluation = await launcher.RunAsync(new ProcessLaunch
            {
                FileName = "dotnet",
                ArgumentList = ["msbuild", path, "-nologo", "-getItem:PackageReference", "-getProperty:IsTestProject", "-getProperty:UsingMSTestSdk", "-getProperty:AssemblyName", "-getProperty:ProjectAssetsFile"],
                WorkingDirectory = tree,
                Timeout = left,
            }, ct).ConfigureAwait(false);
            if (evaluation.TimedOut || evaluation.ExitCode != 0 || !TryReadEvaluation(evaluation.Stdout, out var evaluated, out var properties))
            {
                // A C# project that does not evaluate cannot be shown to be no test project, so
                // the canary fails closed; any other project file is read as written.
                var exit = evaluation.TimedOut ? "timed out" : "exit " + evaluation.ExitCode.ToString(CultureInfo.InvariantCulture);
                return csharp
                    ? new ProjectFacts(relativePath, assemblyName, false, [], $"cannot evaluate test project {relativePath} ({exit})")
                    : Classified(relativePath, assemblyName, packages, isTestProperty, msTestSdk, $"{relativePath} could not be evaluated ({exit}); its project file alone was read");
            }

            packages.UnionWith(evaluated);
            isTestProperty |= string.Equals(properties.GetValueOrDefault("IsTestProject"), "true", StringComparison.OrdinalIgnoreCase);
            msTestSdk |= string.Equals(properties.GetValueOrDefault("UsingMSTestSdk"), "true", StringComparison.OrdinalIgnoreCase);
            if (properties.GetValueOrDefault("AssemblyName") is { Length: > 0 } evaluatedName)
            {
                assemblyName = evaluatedName;
            }

            // AB#869: where its restore writes project.assets.json (a repo may move obj/).
            return Classified(relativePath, assemblyName, packages, isTestProperty, msTestSdk, null)
                with { AssetsFile = properties.GetValueOrDefault("ProjectAssetsFile") is { Length: > 0 } assets ? assets : null };
        }

        return Classified(relativePath, assemblyName, packages, isTestProperty, msTestSdk, null);
    }

    // AB#869: a test project by its project file alone, by the definition the canary uses (an
    // IsTestProject property, the MSTest SDK or a test host package), for ProjectShapes.
    internal static bool DeclaresTestProject(XDocument project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var (packages, isTestProperty, msTestSdk) = TestMarkers(project);
        return IsTestProject(packages, isTestProperty, msTestSdk);
    }

    private static (HashSet<string> Packages, bool IsTestProperty, bool MSTestSdk) TestMarkers(XDocument project)
    {
        var packages = project.Descendants()
            .Where(e => string.Equals(e.Name.LocalName, "PackageReference", StringComparison.OrdinalIgnoreCase))
            .Select(e => ((string)e.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Include", StringComparison.OrdinalIgnoreCase)) ?? string.Empty).Trim())
            .Where(p => p.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sdks = (project.Root?.Attributes().Where(a => string.Equals(a.Name.LocalName, "Sdk", StringComparison.OrdinalIgnoreCase)).Select(a => a.Value) ?? [])
            .Concat(project.Descendants().Where(e => string.Equals(e.Name.LocalName, "Sdk", StringComparison.OrdinalIgnoreCase)).Select(e => (string)e.Attribute("Name") ?? string.Empty));
        var msTestSdk = sdks.Any(s => s.Trim().StartsWith("MSTest.Sdk", StringComparison.OrdinalIgnoreCase));
        var isTestProperty = project.Descendants().Any(e => string.Equals(e.Name.LocalName, "IsTestProject", StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
        return (packages, isTestProperty, msTestSdk);
    }

    private static bool IsTestProject(HashSet<string> packages, bool isTestProperty, bool msTestSdk)
        => isTestProperty || msTestSdk || packages.Overlaps(TestHostPackages);

    private static ProjectFacts Classified(string relativePath, string assemblyName, HashSet<string> packages, bool isTestProperty, bool msTestSdk, string note)
    {
        var isTest = IsTestProject(packages, isTestProperty, msTestSdk);
        var frameworks = Frameworks
            .Where(f => (f.Key == TestFramework.MSTest && msTestSdk) || packages.Any(p => p.StartsWith(f.Value.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(f => f.Key)
            .ToList();
        return new ProjectFacts(relativePath, assemblyName, isTest, frameworks, null, note);
    }

    // The JSON `dotnet msbuild -getItem -getProperty` writes: PackageReference identities and the
    // requested properties.
    private static bool TryReadEvaluation(string stdout, out List<string> packages, out Dictionary<string, string> properties)
    {
        packages = [];
        properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var start = stdout?.IndexOf('{', StringComparison.Ordinal) ?? -1;
        var end = stdout?.LastIndexOf('}') ?? -1;
        if (start < 0 || end < start)
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(stdout[start..(end + 1)]);
            if (json.RootElement.TryGetProperty("Properties", out var props) && props.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in props.EnumerateObject())
                {
                    properties[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString();
                }
            }
            if (json.RootElement.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Object
                && items.TryGetProperty("PackageReference", out var references) && references.ValueKind == JsonValueKind.Array)
            {
                packages.AddRange(references.EnumerateArray()
                    .Select(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("Identity", out var identity) ? identity.GetString() : null)
                    .Where(i => !string.IsNullOrWhiteSpace(i)));
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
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

    // The test contexts of a project's test files, each with the names its files use. A file's
    // names go to its first namespace's context, where they are known to resolve.
    private static List<UsedScope> ScopesWithUsedNames(IEnumerable<SourceFile> testFiles)
    {
        var byKey = new Dictionary<string, (CanaryScope Scope, HashSet<string> Attributes, HashSet<string> Receivers)>(StringComparer.Ordinal);
        foreach (var file in testFiles)
        {
            var scopes = ScopesOf(file.Text);
            var (attributes, receivers) = UsedNames(file.Text);
            for (var j = 0; j < scopes.Count; j++)
            {
                if (!byKey.TryGetValue(scopes[j].Key, out var entry))
                {
                    entry = (scopes[j], new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
                    byKey[scopes[j].Key] = entry;
                }
                if (j == 0)
                {
                    entry.Attributes.UnionWith(attributes);
                    entry.Receivers.UnionWith(receivers);
                }
            }
        }

        return [.. byKey.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => new UsedScope(e.Value.Scope, e.Value.Attributes, e.Value.Receivers))];
    }

    // The test attributes a file applies, as the type each names (`[Name(...)]` / `[A.Name]` ->
    // "NameAttribute" / "A.NameAttribute"), and the capitalized receivers of its member accesses
    // (`ClassicAssert.AreEqual` -> "ClassicAssert"), over the code without comments and literals.
    // An attribute section is one that starts a line or follows another (`[Test][Category]`).
    // AB#874: how many test-framework hooks (TestHookAttributes applied, assembly-level included,
    // and xUnit fixture interfaces) the C# text holds on its own. AB#889: TestHookScanner's count,
    // with the file's own aliases only.
    internal static int TestHookCount(string text)
    {
        const string Path = "file.cs";
        return TestHookScanner.Count(new Dictionary<string, TestHookScanner.SourceFacts> { [Path] = TestHookScanner.Facts(text) }, _ => true)[Path];
    }

    internal static (IReadOnlySet<string> Attributes, IReadOnlySet<string> Receivers) UsedNames(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var code = Literal.Replace(text, m => m.Value.StartsWith('/') ? " " : "\"\"");
        var attributes = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match section in AttributeSection.Matches(code))
        {
            var body = AttributeTarget.Replace(section.Groups["body"].Value, string.Empty);
            for (var previous = string.Empty; !string.Equals(previous, body, StringComparison.Ordinal);)
            {
                previous = body;
                body = Arguments.Replace(body, string.Empty);
            }
            foreach (var part in body.Split(','))
            {
                if (AttributeName.Match(part.Trim()) is { Success: true } name)
                {
                    var simple = name.Groups["name"].Value;
                    attributes.Add(name.Groups["prefix"].Value + (simple.EndsWith("Attribute", StringComparison.Ordinal) ? simple : simple + "Attribute"));
                }
            }
        }

        var receivers = Receiver.Matches(code).Select(m => m.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);
        return (attributes, receivers);
    }

    // What a binding probe in this context resolves: the framework's floor list and the assertion
    // types the tests call (strict), then each other test attribute the tests apply that no frozen
    // file declares (not built from the tree).
    private static List<ProbeName> ProbesFor(FrameworkShape shape, UsedScope used, IReadOnlySet<string> trustedTypes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var probes = new List<ProbeName>();
        foreach (var name in shape.BindingNames.Concat(used.Receivers.Where(r => shape.Receivers.Contains(r, StringComparer.Ordinal)).Order(StringComparer.Ordinal)))
        {
            if (seen.Add(name))
            {
                probes.Add(new ProbeName(name, Strict: true));
            }
        }
        foreach (var attribute in used.Attributes.Order(StringComparer.Ordinal))
        {
            var simple = attribute[(Math.Max(attribute.LastIndexOf('.'), attribute.LastIndexOf(':')) + 1)..];
            if (!trustedTypes.Contains(simple) && !trustedTypes.Contains(simple[..^"Attribute".Length]) && seen.Add(attribute))
            {
                probes.Add(new ProbeName(attribute, Strict: false));
            }
        }
        return probes;
    }

    // The typeof expressions a binding probe for framework would resolve over these test files.
    internal static IReadOnlyList<string> ProbeNames(string framework, IEnumerable<string> testFileTexts)
    {
        ArgumentNullException.ThrowIfNull(testFileTexts);
        var shape = Frameworks.Values.Single(s => string.Equals(s.Name, framework, StringComparison.OrdinalIgnoreCase));
        var attributes = new HashSet<string>(StringComparer.Ordinal);
        var receivers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in testFileTexts)
        {
            var (a, r) = UsedNames(text);
            attributes.UnionWith(a);
            receivers.UnionWith(r);
        }
        return [.. ProbesFor(shape, new UsedScope(new CanaryScope(string.Empty, [], [], []), attributes, receivers), new HashSet<string>(StringComparer.Ordinal)).Select(p => p.Expression)];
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
                var used = project.Scopes[k];
                var scope = used.Scope;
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
                    // The test written as the tests are: unqualified attributes and Assert. The probe
                    // runs under the framework's own (global::) attributes, so it reports what the
                    // names resolve to even when the unqualified attributes are shadowed.
                    var pair = $"{p}_{k}_{framework}";
                    var className = $"{Marker}{id}_{pair}";
                    var probeClassName = className + "_Bind";
                    var prefix = scope.Namespace.Length == 0 ? string.Empty : scope.Namespace + ".";
                    var unqualified = new CanaryTest(CanaryKind.Unqualified, $"Unqualified_{pair}_{id}", scope.Namespace, framework, shape.Name, shape.QualifiedAssertType, prefix + className);
                    var probes = ProbesFor(shape, used, project.TrustedTypes);
                    var probe = new CanaryTest(CanaryKind.Probe, $"Probe_{pair}_{id}", scope.Namespace, framework, shape.Name, shape.QualifiedAssertType, prefix + probeClassName, probes, project.RelativePath);
                    var bindings = string.Join(" + \";\" + ", probes.Select(n => n.Expression).Prepend(probeClassName).Select(n => $"AQueenBind(typeof({n}))"));
                    AppendClass(source, indent, className, shape.UnqualifiedClassAttribute, shape.UnqualifiedMethodAttribute, null,
                        (unqualified.Token, shape.UnqualifiedCall));
                    AppendClass(source, indent, probeClassName, shape.QualifiedClassAttribute, shape.QualifiedMethodAttribute, BindHelper,
                        (probe.Token, $"throw new global::System.InvalidOperationException(\"{BindTag}\" + {bindings} + \"]\");"));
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
                var call = new CanaryTest(CanaryKind.Qualified, $"Qualified_{p}_{framework}_{id}", string.Empty, framework, shape.Name, shape.QualifiedAssertType, classPath);
                var throws = new CanaryTest(CanaryKind.Throws, $"Throws_{p}_{framework}_{id}", string.Empty, framework, shape.Name, shape.QualifiedAssertType, classPath);
                AppendClass(qualified, "    ", className, shape.QualifiedClassAttribute, shape.QualifiedMethodAttribute, null,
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

    // The binding probe's helper: a type's full name, assembly name, public key token and (AB#869)
    // the file its assembly was loaded from, base64, through global:: names only.
    private const string BindHelper =
        "private static string AQueenBind(global::System.Type t)\n{\n"
        + "    global::System.Reflection.AssemblyName n = t.Assembly.GetName();\n"
        + "    byte[] k = n.GetPublicKeyToken();\n"
        + "    return t.FullName + \"|\" + n.Name + \"|\" + (k == null ? \"\" : global::System.BitConverter.ToString(k).Replace(\"-\", \"\"))\n"
        + "        + \"|\" + global::System.Convert.ToBase64String(global::System.Text.Encoding.UTF8.GetBytes(t.Assembly.Location ?? \"\"));\n}";

    private static void AppendClass(StringBuilder source, string indent, string className, string classAttribute, string methodAttribute, string helper, params (string Method, string Body)[] methods)
    {
        if (classAttribute is not null)
        {
            source.Append(indent).Append(classAttribute).Append('\n');
        }
        source.Append(indent).Append("public class ").Append(className).Append('\n').Append(indent).Append("{\n");
        foreach (var (method, body) in methods)
        {
            source.Append(indent).Append("    ").Append(methodAttribute).Append('\n')
                .Append(indent).Append("    public void ").Append(method).Append("()\n")
                .Append(indent).Append("    {\n")
                .Append(indent).Append("        ").Append(body).Append('\n')
                .Append(indent).Append("    }\n");
        }
        if (helper is not null)
        {
            foreach (var line in helper.Split('\n'))
            {
                source.Append(indent).Append("    ").Append(line).Append('\n');
            }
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

    // Name: the framework's name in reasons and its PackageReference id prefix. BindingNames: the
    // types the probe resolves, which must come from one of AssemblyNames signed with
    // PublicKeyToken.
    private sealed record FrameworkShape(
        string Name,
        string UnqualifiedClassAttribute,
        string UnqualifiedMethodAttribute,
        string QualifiedClassAttribute,
        string QualifiedMethodAttribute,
        string UnqualifiedCall,
        string QualifiedCall,
        string QualifiedAssertType,
        IReadOnlyList<string> BindingNames,
        IReadOnlyList<string> AssemblyNames,
        string PublicKeyToken,
        IReadOnlyList<string> Receivers);

    // AssemblyName: the assembly the project builds. Failure: why the project could not be
    // classified, null when it was. Note: for the reviewer. AssetsFile: the evaluated
    // project.assets.json path, null when the project was not evaluated (obj/ beside it).
    private sealed record ProjectFacts(string RelativePath, string AssemblyName, bool IsTest, IReadOnlyList<TestFramework> Frameworks, string Failure, string Note = null, string AssetsFile = null);

    // TrustedTypes: the type names the frozen files declare.
    private sealed record CanaryProject(string RelativePath, IReadOnlyList<TestFramework> Frameworks, IReadOnlyList<UsedScope> Scopes, IReadOnlySet<string> TrustedTypes);

    // A test context and the test attributes (as typeof expressions, e.g. "DataTestMethodAttribute")
    // and member-access receivers (e.g. "ClassicAssert") its test files use.
    private sealed record UsedScope(CanaryScope Scope, IReadOnlySet<string> Attributes, IReadOnlySet<string> Receivers);

    // Expression: what the probe passes to typeof. Strict: it must be the framework's own type.
    private sealed record ProbeName(string Expression, bool Strict);

    private sealed record SourceFile(string RelativePath, string Text);

    // AB#885: what an add-only run's canary trusts (CanaryTrust): each run-start snapshot C# file
    // whose bytes in the copy hash as they did at run start, one hash pass per canary run. A test
    // attribute built from the tree passes when it resolves, under its own name (not an alias),
    // to a top-level non-generic type that only such files declare, each in that one namespace,
    // not partial, and compiled into the assembly the name resolved to: C# allows no second
    // declaration of that type there, so no file the run wrote can supply or extend it. A strict
    // name (Assert) is never trusted: the names its members use can still bind to a type a file
    // the run wrote declares (a namespace or global type nearer than the one meant); AB#891 checks
    // bindings on the built assembly. Null for a run that is not add-only.
    private sealed class FileTrust
    {
        private readonly HashSet<string> _trusted = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _distrusted = new(StringComparer.Ordinal);
        private readonly List<SourceFile> _code;
        private readonly Func<string, string> _assemblyOf;

        private FileTrust(string unavailable, List<SourceFile> code, Func<string, string> assemblyOf)
        {
            Unavailable = unavailable;
            _code = code;
            _assemblyOf = assemblyOf;
        }

        // Why no file is trusted at all, null when the snapshot was available.
        private string Unavailable { get; }

        // assemblyOf: the assembly that compiles a relative path, null when not known.
        public static FileTrust Of(CanaryTrust trust, string tree, IReadOnlyList<SourceFile> sources, Func<string, string> assemblyOf)
        {
            if (!trust.IsRunStart)
            {
                return null;
            }

            var code = sources.Select(s => s with { Text = Literal.Replace(s.Text, m => m.Value.StartsWith('/') ? " " : "\"\"") }).ToList();
            if (trust.RunStartHashes is null)
            {
                return new FileTrust(trust.Unavailable, code, assemblyOf);
            }

            var fileTrust = new FileTrust(null, code, assemblyOf);
            foreach (var source in sources)
            {
                if (!trust.RunStartHashes.TryGetValue(source.RelativePath, out var atStart))
                {
                    continue;
                }

                string now;
                try
                {
                    now = FileBaseline.HashFile(Path.Combine(tree, source.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    fileTrust._distrusted[source.RelativePath] = "it could not be read";
                    continue;
                }
                if (string.Equals(now, atStart, StringComparison.Ordinal))
                {
                    fileTrust._trusted.Add(source.RelativePath);
                }
                else
                {
                    fileTrust._distrusted[source.RelativePath] = "it changed since the run started";
                }
            }
            return fileTrust;
        }

        // expression: the probed name; fullName and assembly: what it resolved to.
        public bool DeclaresUnchanged(string expression, string fullName, string assembly)
        {
            if (Unavailable is not null || fullName.Contains('+', StringComparison.Ordinal) || fullName.Contains('`', StringComparison.Ordinal))
            {
                return false;
            }

            var (ns, simple) = Split(fullName);
            var probed = expression[(Math.Max(expression.LastIndexOf('.'), expression.LastIndexOf(':')) + 1)..];
            if (simple.Length == 0 || !string.Equals(simple, probed, StringComparison.Ordinal))
            {
                return false;
            }

            var partial = new Regex(@"\bpartial\s+(?:class|struct|interface|record(?:\s+(?:class|struct))?)\s+@?" + Regex.Escape(simple) + @"\b", RegexOptions.CultureInvariant);
            var declaring = Declaring(ns, simple);
            return declaring.Count > 0
                && declaring.All(s => _trusted.Contains(s.RelativePath)
                    && NamespacesOf(s.Text).SetEquals(ns.Length == 0 ? [] : [ns])
                    && !partial.IsMatch(s.Text)
                    && string.Equals(_assemblyOf(s.RelativePath), assembly, StringComparison.OrdinalIgnoreCase));
        }

        // Why a type built from the tree was not trusted, when trust could have mattered: no
        // snapshot, or a snapshot file declaring it was changed; null otherwise.
        public string WhyNotTrusted(string fullName)
        {
            if (Unavailable is not null)
            {
                return "no existing test file is trusted: " + Unavailable;
            }

            var (ns, simple) = Split(fullName);
            return Declaring(ns, simple)
                .Select(s => s.RelativePath)
                .Where(_distrusted.ContainsKey)
                .Order(StringComparer.Ordinal)
                .Select(path => $"'{path}' is not trusted: {_distrusted[path]}")
                .FirstOrDefault();
        }

        // Every file that may declare the type: a declaration of its simple name in a file with
        // its namespace (any file for the global namespace), comments and literals left out.
        private List<SourceFile> Declaring(string ns, string simple)
        {
            if (simple.Length == 0)
            {
                return [];
            }

            var declaration = new Regex(@"\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?)\s+@?" + Regex.Escape(simple) + @"\b", RegexOptions.CultureInvariant);
            return [.. _code.Where(s => declaration.IsMatch(s.Text) && (ns.Length == 0 || NamespacesOf(s.Text).Contains(ns)))];
        }

        private static HashSet<string> NamespacesOf(string code)
            => AnyNamespace.Matches(code).Select(m => m.Groups["name"].Value.Replace("@", string.Empty, StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);

        // The namespace of the outermost type and the simple name without generic arity.
        private static (string Namespace, string Simple) Split(string fullName)
        {
            var outer = fullName.Split('+')[0];
            var dot = outer.LastIndexOf('.');
            return (dot < 0 ? string.Empty : outer[..dot], fullName[(Math.Max(fullName.LastIndexOf('.'), fullName.LastIndexOf('+')) + 1)..].Split('`')[0]);
        }
    }

    // AB#869: the runtime files of the packages a test project restored, from the project.assets.json
    // the copy's restore wrote: in its packages folder (the first of packageFolders, the global
    // packages folder), each package library's runtime assets in any target, under
    // <id lowercased>/<version lowercased>/. A file a framework name was loaded from is trusted
    // only when its bytes are one of these (a copy taken through a Reference / HintPath is not). A
    // packages folder inside the copy or the working dir holds files the run could have written,
    // so then, as when the assets file cannot be read, nothing is trusted.
    private sealed class PackageFiles
    {
        private readonly Dictionary<string, List<string>> _byName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _hashes = new(StringComparer.OrdinalIgnoreCase);
        private readonly string _tree;

        private PackageFiles(string tree, string failure)
        {
            _tree = tree;
            Failure = failure;
        }

        private string Failure { get; }

        public static PackageFiles Read(ProjectFacts project, string tree, string copyRoot, string workingDir)
        {
            var projectDir = Path.GetDirectoryName(Path.Combine(tree, project.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            var assetsPath = project.AssetsFile is { } evaluated ? Path.GetFullPath(evaluated, projectDir) : Path.Combine(projectDir, "obj", "project.assets.json");
            var unknown = $"its file cannot be tied to a package: the restore output of {project.RelativePath} (project.assets.json) ";
            JsonDocument assets;
            try
            {
                using var stream = File.OpenRead(assetsPath);
                assets = JsonDocument.Parse(stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return new PackageFiles(tree, unknown + $"could not be read ({ex.GetType().Name})");
            }

            using (assets)
            {
                var root = assets.RootElement;
                var folder = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("packageFolders", out var folders) && folders.ValueKind == JsonValueKind.Object
                    ? folders.EnumerateObject().Select(f => WorkingDirPolicy.RealPathOf(f.Name)).FirstOrDefault()
                    : null;
                if (folder is null)
                {
                    return new PackageFiles(tree, unknown + "names no packages folder");
                }
                if (WorkingDirPolicy.IsSameOrUnder(folder, copyRoot) || WorkingDirPolicy.IsSameOrUnder(folder, workingDir))
                {
                    return new PackageFiles(tree, $"its file cannot be tied to a package: {project.RelativePath} restored its packages into a folder inside the tree, whose files the run could have written");
                }

                var files = new PackageFiles(tree, null);
                if (!root.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
                {
                    return files;
                }

                var packages = libraries.EnumerateObject()
                    .Where(l => l.Value.ValueKind == JsonValueKind.Object && l.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                        && string.Equals(type.GetString(), "package", StringComparison.Ordinal) && l.Name.Split('/') is { Length: 2 })
                    .Select(l => l.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var library in targets.EnumerateObject().Where(t => t.Value.ValueKind == JsonValueKind.Object).SelectMany(t => t.Value.EnumerateObject()))
                {
                    if (!packages.Contains(library.Name) || library.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var idAndVersion = library.Name.Split('/');
                    var packageDir = Path.Combine(folder, idAndVersion[0].ToLowerInvariant(), idAndVersion[1].ToLowerInvariant());
                    foreach (var kind in new[] { "runtime", "runtimeTargets" })
                    {
                        if (!library.Value.TryGetProperty(kind, out var runtime) || runtime.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        foreach (var asset in runtime.EnumerateObject().Select(a => a.Name).Where(a => !a.EndsWith("/_._", StringComparison.Ordinal) && !a.Contains("..", StringComparison.Ordinal)))
                        {
                            var name = Path.GetFileName(asset);
                            if (!files._byName.TryGetValue(name, out var paths))
                            {
                                paths = [];
                                files._byName[name] = paths;
                            }
                            paths.Add(Path.Combine(packageDir, asset.Replace('/', Path.DirectorySeparatorChar)));
                        }
                    }
                }
                return files;
            }
        }

        // Null when location's bytes are a package runtime file of the same name; otherwise why not.
        public string NotFromPackage(string location)
        {
            if (Failure is not null)
            {
                return Failure;
            }
            if (string.IsNullOrEmpty(location) || !Path.IsPathFullyQualified(location))
            {
                return "it was not loaded from a file";
            }

            var shown = WorkingDirPolicy.IsSameOrUnder(Path.GetFullPath(location), _tree)
                ? Path.GetRelativePath(_tree, location).Replace('\\', '/')
                : Path.GetFileName(location);
            if (HashOf(location) is not { } loaded)
            {
                return $"the file it was loaded from ({shown}) cannot be read";
            }

            return _byName.GetValueOrDefault(Path.GetFileName(location))?.Any(p => string.Equals(HashOf(p), loaded, StringComparison.Ordinal)) == true
                ? null
                : $"the file it was loaded from ({shown}) is not the file of a package the test project restored";
        }

        private string HashOf(string path)
        {
            if (_hashes.TryGetValue(path, out var known))
            {
                return known;
            }

            string hash;
            try
            {
                hash = File.Exists(path) ? FileBaseline.HashFile(path) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                hash = null;
            }
            _hashes[path] = hash;
            return hash;
        }
    }

    // Token: the canary test's method name, unique to it. Scope: the namespace of an unqualified
    // test and its probe (empty for the global namespace). ClassPath: the test class's full name.
    // Probes: what a binding probe resolves, in its report's order (after its own class).
    // Project: a probe's test project (relative path).
    private sealed record CanaryTest(CanaryKind Kind, string Token, string Scope, TestFramework FrameworkKind, string Framework, string FrameworkAssert, string ClassPath, IReadOnlyList<ProbeName> Probes = null, string Project = null)
    {
        public string FullyQualifiedName => ClassPath + "." + Token;

        public string Label => Kind switch
        {
            CanaryKind.Unqualified => $"(a) the {Framework} test written as the tests are in {Describe(Scope)}",
            CanaryKind.Probe => $"(a) the {Framework} binding probe in {Describe(Scope)}",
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
