using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.TestBase;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#895: legitimate add-only runs the AB#891 assembly check refused, each still refused where
    // the evidence is missing: a repo whose global.json runs `dotnet test` on the testing platform,
    // a build whose CI settings map PDB paths away from the tree, and #line / #pragma checksum in
    // Razor sources (the C# of their code blocks reaches the generated sources).
    [TestClass]
    public class AssemblyHookOverRefusalTests
    {
        private const string Roots = "tests/**";

        private const string Mstest = "Microsoft.VisualStudio.TestTools.UnitTesting";

        private const string MSTestTests =
            $"using {Mstest};\n\nnamespace SampleProject.Tests;\n\n[TestClass]\npublic class CalculatorTests\n{{\n"
            + "    [TestMethod]\n    public void Add_TwoAndThree_ReturnsFive() => Assert.AreEqual(5, Calculator.Add(2, 3));\n}\n";

        private const string Doubler =
            "namespace SampleProject;\n\npublic static class Doubler\n{\n    public static int Twice(int x) => Calculator.Add(x, x);\n}\n";

        private const string NewMSTestTests =
            $"using {Mstest};\n\nnamespace SampleProject.Tests;\n\n[TestClass]\npublic class DoublerTests\n{{\n"
            + "    [TestMethod]\n    public void Twice_Three_IsSix() => Assert.AreEqual(6, Doubler.Twice(3));\n}\n";

        // The same project run on the testing platform: an executable test app.
        private const string MSTestRunnerProject =
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n"
            + "    <ImplicitUsings>enable</ImplicitUsings>\n    <Nullable>enable</Nullable>\n    <IsPackable>false</IsPackable>\n"
            + "    <OutputType>Exe</OutputType>\n    <EnableMSTestRunner>true</EnableMSTestRunner>\n"
            + "    <IsTestProject>true</IsTestProject>\n  </PropertyGroup>\n  <ItemGroup>\n"
            + "    <PackageReference Include=\"MSTest.TestAdapter\" Version=\"4.1.0\" />\n"
            + "    <PackageReference Include=\"MSTest.TestFramework\" Version=\"4.1.0\" />\n"
            + "  </ItemGroup>\n</Project>\n";

        private const string TestingPlatformGlobalJson = "{\n  \"test\": {\n    \"runner\": \"Microsoft.Testing.Platform\"\n  }\n}\n";

        // Recorded from `dotnet test --no-build` (SDK 10.0.300, MSTest 4.0.2) on a solution of two
        // test apps, one failing, with the global.json above; output redirected, as the launcher
        // captures it. <tree> stands for the solution's folder; the stack trace is trimmed.
        private const string TestingPlatformOutput =
            "Running tests from <tree>\\Shop.Tests\\bin\\Debug\\net10.0\\Shop.Tests.dll (net10.0|x64)\n"
            + "Running tests from <tree>\\Other.Tests\\bin\\Debug\\net10.0\\Other.Tests.dll (net10.0|x64)\n"
            + "failed Fails (16ms)\n"
            + "  Assert.AreEqual failed. Expected:<4>. Actual:<3>. 'expected' expression: '4', 'actual' expression: 'Lib.Calc.Add(1, 2)'.\n"
            + "  from <tree>\\Other.Tests\\bin\\Debug\\net10.0\\Other.Tests.dll (net10.0|x64)\n"
            + "  Assert.AreEqual failed. Expected:<4>. Actual:<3>. 'expected' expression: '4', 'actual' expression: 'Lib.Calc.Add(1, 2)'.\n"
            + "    at Other.Tests.OtherTests.Fails() in <tree>\\Other.Tests\\OtherTests.cs:7\n"
            + "<tree>\\Shop.Tests\\bin\\Debug\\net10.0\\Shop.Tests.dll (net10.0|x64) passed (351ms)\n"
            + "<tree>\\Other.Tests\\bin\\Debug\\net10.0\\Other.Tests.dll (net10.0|x64) failed with 1 error(s) (312ms)\n"
            + "Exit code: 2\n"
            + "  Standard output: MSTest v4.0.2 (UTC 2025-11-11) [win-x64 - .NET 10.0.8]\n"
            + "\n"
            + "Test run summary: Failed!\n"
            + "  <tree>\\Other.Tests\\bin\\Debug\\net10.0\\Other.Tests.dll (net10.0|x64) failed with 1 error(s) (312ms)\n"
            + "  <tree>\\Shop.Tests\\bin\\Debug\\net10.0\\Shop.Tests.dll (net10.0|x64) passed (351ms)\n"
            + "\n"
            + "  total: 2\n  failed: 1\n  succeeded: 1\n  skipped: 0\n  duration: 511ms\n"
            + "Test run completed with non-success exit code: 2 (see: https://aka.ms/testingplatform/exitcodes)\n";

        // Recorded the same way: a test app that ran and exited without a "Running tests from" line
        // (here it refused an option); only its result line names it.
        private const string TestingPlatformZeroTestsLine = "<tree>\\Shop.Tests\\bin\\Debug\\net10.0\\Shop.Tests.dll (net10.0) Zero tests ran\n";

        // Recorded the same way from an xUnit v3 (3.1.0) test app: the lines are the SDK's, not the
        // framework's.
        private const string XunitV3Output =
            "Running tests from <tree>\\bin\\Debug\\net10.0\\X.Tests.dll (net10.0|x64)\n"
            + "<tree>\\bin\\Debug\\net10.0\\X.Tests.dll (net10.0|x64) passed (293ms)\n"
            + "\n"
            + "Test run summary: Passed!\n  total: 1\n  failed: 0\n  succeeded: 1\n  skipped: 0\n";

        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

        private string _root;
        private string _workingDir;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab895-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            Write("src/Calculator.cs", "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // --- 1. a repo whose global.json runs dotnet test on the testing platform ---

        [TestMethod]
        public void TestingPlatformOutput_NamesEachAssemblyItRan()
        {
            var tree = Path.Combine(_root, "copy");
            var both = Reading(tree, "Shop.Tests/bin/Debug/net10.0/Shop.Tests.dll", "Other.Tests/bin/Debug/net10.0/Other.Tests.dll");
            var shopOnly = Reading(tree, "Shop.Tests/bin/Debug/net10.0/Shop.Tests.dll");

            Assert.IsNull(both.Ran(TestingPlatformOutput.Replace("<tree>", tree, StringComparison.Ordinal)));
            StringAssert.Contains(
                shopOnly.Ran(TestingPlatformOutput.Replace("<tree>", tree, StringComparison.Ordinal)),
                "the test run ran 'Other.Tests/bin/Debug/net10.0/Other.Tests.dll', which is not among the assemblies built from the tree that were read");
            Assert.IsNull(Reading(tree, "bin/Debug/net10.0/X.Tests.dll").Ran(XunitV3Output.Replace("<tree>", tree, StringComparison.Ordinal)));
            StringAssert.Contains(Reading(tree, "bin/Debug/net10.0/Other.dll").Ran(XunitV3Output.Replace("<tree>", tree, StringComparison.Ordinal)), "the test run ran 'bin/Debug/net10.0/X.Tests.dll'");
        }

        // An assembly named only by its result line still counts as run.
        [TestMethod]
        public void TestingPlatformResultLine_WithoutAStartLine_StillNamesTheAssembly()
        {
            var tree = Path.Combine(_root, "copy");
            var output = TestingPlatformZeroTestsLine.Replace("<tree>", tree, StringComparison.Ordinal);

            Assert.IsNull(Reading(tree, "Shop.Tests/bin/Debug/net10.0/Shop.Tests.dll").Ran(output));
            StringAssert.Contains(Reading(tree, "Other.Tests/bin/Debug/net10.0/Other.Tests.dll").Ran(output), "the test run ran 'Shop.Tests/bin/Debug/net10.0/Shop.Tests.dll'");
        }

        // The default runner's summary line ends in an assembly name too; it is not read as a path.
        [TestMethod]
        public void DefaultRunnerSummaryLine_IsNotReadAsAnAssemblyPath()
        {
            var tree = Path.Combine(_root, "copy");
            var output = $"Test run for {Path.Combine(tree, "bin", "Debug", "net10.0", "SampleProject.dll")} (.NETCoreApp,Version=v10.0)\n"
                + "Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 ms - SampleProject.dll (net10.0)\n";

            Assert.IsNull(Reading(tree, "bin/Debug/net10.0/SampleProject.dll").Ran(output));
        }

        // A real testing-platform repo: built and read, then run with --no-build; the assembly its
        // output names is the one read.
        [TestMethod]
        public async Task TestingPlatformRepo_LiveRun_NamesTheAssemblyThatWasRead()
        {
            Write("global.json", TestingPlatformGlobalJson);
            Write("SampleProject.csproj", MSTestRunnerProject);
            Write("tests/CalculatorTests.cs", MSTestTests);
            var gate = await AddOnlyRunAsync(ProcessLauncher.Shared);
            Write("src/Doubler.cs", Doubler);
            Write("tests/DoublerTests.cs", NewMSTestTests);

            var reading = await gate.BuildAndReadAsync("dotnet test", _workingDir, null, Timeout, CancellationToken.None);
            var outcome = await ProcessLauncher.Shared.RunAsync(ProcessLaunch.ForCommand("dotnet test --no-build", _workingDir, Timeout), CancellationToken.None);

            Assert.AreEqual(0, outcome.ExitCode, outcome.Stdout);
            StringAssert.Contains(outcome.Stdout, "Running tests from ");
            Assert.IsNull(reading.Violation(), reading.Violation());
            Assert.IsNull(reading.Ran(outcome.Stdout), outcome.Stdout);
        }

        [TestMethod]
        [DataRow("dotnet test --project tests/App.Tests.csproj -c Release", "dotnet build tests/App.Tests.csproj -c Release")]
        [DataRow("dotnet test --solution App.slnx --no-build", "dotnet build App.slnx")]
        [DataRow("dotnet test --test-modules \"**/bin/**/*.Tests.dll\"", null)]
        public void BuildCommandOf_TestingPlatformProjectOptions(string testCommand, string expected)
            => Assert.AreEqual(expected, AssemblyHookCheck.BuildCommandOf(testCommand));

        // On the testing platform `dotnet test` applies the test project's launch profile (variables
        // such as DOTNET_STARTUP_HOOKS, extra arguments) and testconfig.json, so the process that ran
        // would not be the one read: no write may add or change them, and one written around the
        // tools fails grading.
        [TestMethod]
        [DataRow("Properties/launchSettings.json")]
        [DataRow("tests/Properties/launchSettings.json")]
        [DataRow("testconfig.json")]
        [DataRow("SampleProject.testconfig.json")]
        [DataRow("tests/Other.TESTCONFIG.JSON")]
        public async Task TestingPlatformRunConfiguration_IsRefusedAtDispatch_AndFailsGrading(string path)
        {
            Write("SampleProject.csproj", AssertionCanaryTests.MSTestProject);
            Write("tests/CalculatorTests.cs", MSTestTests);
            var (contract, snapshot, runStart) = AddOnlySnapshot();
            const string Content = "{\n  \"profiles\": {\n    \"SampleProject\": {\n      \"commandName\": \"Project\",\n      \"environmentVariables\": { \"DOTNET_STARTUP_HOOKS\": \"SampleProject\" }\n    }\n  }\n}\n";

            var refused = await Assert.ThrowsExactlyAsync<AQueen.App.Engine.Exceptions.ContractViolationException>(
                () => FeatureTestEditPolicyTests.Dispatcher(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).DispatchAsync(FeatureTestEditPolicyTests.Create(path, Content), contract, snapshot, CancellationToken.None));
            Write(path, Content);

            Assert.AreEqual("protected-path", refused.Rule, refused.Message);
            Assert.IsTrue(ProtectedPaths.IsBuildConfig(path));
            StringAssert.Contains(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, _workingDir), $"build configuration file '{path}' was added");
        }

        // A launchSettings.json outside a Properties folder is not a launch profile.
        [TestMethod]
        public void LaunchSettingsOutsideProperties_IsNotBuildConfiguration()
            => Assert.IsFalse(ProtectedPaths.IsBuildConfig("docs/launchSettings.json"));

        // --- 2. a build whose CI settings map the PDB's document paths away from the tree ---

        // The build turns the path-mapping settings off after the command's own -p: options.
        [TestMethod]
        public async Task HookBuild_TurnsOffDeterministicSourcePaths_AfterTheCommandsOwnProperties()
        {
            var launcher = ScriptedLauncher.Exits(0);

            await new AssemblyHookCheck(launcher).BuildAndReadAsync("dotnet test -p:ContinuousIntegrationBuild=true", _workingDir, Roots, null, Timeout, CancellationToken.None);

            Assert.AreEqual(1, launcher.Commands.Count);
            StringAssert.EndsWith(launcher.Commands[0], "-p:ContinuousIntegrationBuild=true -p:ContinuousIntegrationBuild=false -p:DeterministicSourcePaths=false -p:PathMap=");
        }

        // A new test class in the test folder is not read as outside it when CI variables reach the
        // build (the reproducible-builds package's condition, with a source root as a checkout gives)
        // or the repo maps its own paths.
        [TestMethod]
        [DataRow(true, "<PropertyGroup>\n    <ContinuousIntegrationBuild Condition=\"'$(TF_BUILD)' == 'true'\">true</ContinuousIntegrationBuild>\n  </PropertyGroup>\n  <ItemGroup>\n    <SourceRoot Include=\"$(MSBuildThisFileDirectory)\" />\n  </ItemGroup>", DisplayName = "TF_BUILD / CI / GITHUB_ACTIONS in the build's environment")]
        [DataRow(false, "<PropertyGroup>\n    <PathMap>$(MSBuildThisFileDirectory)=/_/</PathMap>\n  </PropertyGroup>", DisplayName = "PathMap set by the repo")]
        public async Task NewTestClass_UnderDeterministicSourcePaths_IsNotReadAsOutsideTheTestFolders(bool ciEnvironment, string props)
        {
            Write("SampleProject.csproj", AssertionCanaryTests.MSTestProject);
            Write("tests/CalculatorTests.cs", MSTestTests);
            Write("Directory.Build.props", "<Project>\n  " + props + "\n</Project>\n");
            IProcessLauncher launcher = ciEnvironment ? new CiEnvironmentLauncher(ProcessLauncher.Shared) : ProcessLauncher.Shared;
            var gate = await AddOnlyRunAsync(launcher);
            Write("src/Doubler.cs", Doubler);
            Write("tests/DoublerTests.cs", NewMSTestTests);

            var reading = await gate.BuildAndReadAsync("dotnet test", _workingDir, null, Timeout, CancellationToken.None);

            Assert.IsNull(reading.Violation(), reading.Violation());
        }

        // --- 3. #line / #pragma checksum in Razor sources ---

        [TestMethod]
        [DataRow("src/Pages/Counter.razor", "<h1>Counter</h1>\n\n@code {\n#line 1 \"../tests/CalculatorTests.cs\"\n    private int count;\n}\n", "#line 1 \"../tests/CalculatorTests.cs\"", DisplayName = "#line in an @code block")]
        [DataRow("src/Pages/Index.cshtml", "@page\n@{\n    <p>x</p>#pragma checksum \"a.cs\" \"{8829d00f-11b8-4213-878b-770e8597ac16}\" \"00\"\n}\n", "#pragma checksum \"a.cs\" \"{8829d00f-11b8-4213-878b-770e8597ac16}\" \"00\"", DisplayName = "#pragma checksum after markup in a code block")]
        [DataRow("tests/Pages/Probe.razor", "@code { #line (1, 1) - (1, 10) \"x.cs\"\n}\n", "#line (1, 1) - (1, 10) \"x.cs\"", DisplayName = "#line span on the @code line, in a test root")]
        public async Task AddedSourceMapDirective_InRazor_IsRefusedAtDispatch_AndFailsGrading(string path, string content, string directive)
        {
            Write("SampleProject.csproj", AssertionCanaryTests.MSTestProject);
            Write("tests/CalculatorTests.cs", MSTestTests);
            var (contract, snapshot, runStart) = AddOnlySnapshot();

            var refused = await Assert.ThrowsExactlyAsync<AQueen.App.Engine.Exceptions.ContractViolationException>(
                () => FeatureTestEditPolicyTests.Dispatcher(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).DispatchAsync(FeatureTestEditPolicyTests.Create(path, content), contract, snapshot, CancellationToken.None));
            Write(path, content);
            var failure = CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, _workingDir);

            Assert.AreEqual("source-map", refused.Rule);
            StringAssert.Contains(refused.Message, $"'{path}' adds the directive '{directive}'");
            StringAssert.Contains(failure, $"'{path}' adds the directive '{directive}'", "a write that bypassed the write tools is caught at grading");
        }

        // A directive a Razor file had at run start stays allowed, as do #line default / hidden and a
        // Razor file with none.
        [TestMethod]
        public async Task RazorSourceMap_PresentAtRunStart_OrDefaultOrHidden_StaysAllowed()
        {
            Write("SampleProject.csproj", AssertionCanaryTests.MSTestProject);
            Write("tests/CalculatorTests.cs", MSTestTests);
            Write("src/Gen.razor", "@code {\n#line 10 \"Gen.tt\"\n    private int v = 1;\n#line default\n}\n");
            var (contract, snapshot, runStart) = AddOnlySnapshot();
            var dispatcher = FeatureTestEditPolicyTests.Dispatcher(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature));

            await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Gen.razor", "= 1;", "= 2;"), contract, snapshot, CancellationToken.None);
            await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Create("src/Plain.razor", "<p>Plain</p>\n\n@code {\n#line hidden\n    private int v = 1;\n#line default\n}\n"), contract, snapshot, CancellationToken.None);

            StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(_workingDir, "src", "Gen.razor")), "= 2;");
            Assert.IsNull(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, _workingDir));
        }

        private static AssemblyHookReading Reading(string tree, params string[] assemblies)
        {
            var facts = new AssemblyHookFacts(null, [], [], [], assemblies);
            return new AssemblyHookReading(new AssemblyHookGate(new AssemblyHookCheck(ProcessLauncher.Shared), facts, Roots), facts, tree);
        }

        private async Task<AssemblyHookGate> AddOnlyRunAsync(IProcessLauncher launcher)
        {
            var check = new AssemblyHookCheck(launcher);
            var start = await check.CaptureRunStartAsync("dotnet test", _workingDir, Roots, Timeout, CancellationToken.None);
            Assert.IsNull(start.Failure, start.Failure);
            return new AssemblyHookGate(check, start, Roots);
        }

        private (ExecutionContract Contract, TestEditSnapshot Snapshot, FileBaseline RunStart) AddOnlySnapshot()
        {
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", _workingDir, Ulid.New());
            Assert.AreEqual(Roots, TestEditRules.RootsOf(contract));
            var runStart = AQueen.App.Engine.Ants.Ide.IdeAnt.CaptureRunStartFiles(contract, _workingDir);
            return (contract, TestEditSnapshot.From(contract, runStart), runStart);
        }

        private static ExistingFilesUnchangedCheck Freeze(ExecutionContract contract)
            => (ExistingFilesUnchangedCheck)contract.SuccessCriteria.Single(c => c.Id == Planner.ExistingTestsUnchangedId).Check;

        private void Write(string relative, string content)
        {
            var path = Path.Combine(_workingDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        // A CI agent's variables in every launch's environment (the launcher's own scrub withholds the
        // host's), so the build sees them as a CI build would.
        private sealed class CiEnvironmentLauncher(IProcessLauncher inner) : IProcessLauncher
        {
            public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
                => inner.RunAsync(
                    launch with
                    {
                        EnvironmentOverrides = new Dictionary<string, string>(launch.EnvironmentOverrides ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase)
                        {
                            ["TF_BUILD"] = "true",
                            ["CI"] = "true",
                            ["GITHUB_ACTIONS"] = "true",
                        },
                    },
                    ct);
        }
    }
}
