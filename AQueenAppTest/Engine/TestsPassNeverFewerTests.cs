using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#861: the default tests-pass criterion must not pass when build configuration
    // excludes tests. Driven against a real copy of the SampleProject fixture.
    [TestClass]
    public class TestsPassNeverFewerTests
    {
        private const string FixedCalculator =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n";

        private const string SmokeTests =
            "namespace SampleProject.Tests;\n\npublic class SmokeTests\n{\n    [Fact]\n    public void Smoke_AlwaysPasses() => Assert.True(true);\n}\n";

        private const string SkippedTests =
            "namespace SampleProject.Tests;\n\npublic class SkippedTests\n{\n    [Fact(Skip = \"flaky on CI\")]\n    public void Skipped_Flaky() => Assert.True(false);\n}\n";

        private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);

        private string _root;
        private string _workingDir;
        private string _runsRoot;
        private ExecutionContract _contract;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab861-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            _runsRoot = Path.Combine(_root, "runs");
            _contract = ContractFactory.IdeContract(_workingDir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // (a) A Directory.Build.targets that compiles out the only test file: VSTest prints
        // "No test is available" and exits 0.
        [TestMethod]
        public async Task TargetsFileRemovingTheOnlyTestFile_FailsTestsPass()
        {
            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(
                Path.Combine(_workingDir, "Directory.Build.targets"),
                "<Project><ItemGroup><Compile Remove=\"tests/CalculatorTests.cs\" /></ItemGroup></Project>"));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None),
                "a suite with no test left must not pass tests-pass");
            StringAssert.Contains(commands.FailureOf(TestsPass()), "0 tests ran");
        }

        // (b) A csproj Compile Remove of the failing test file, with another test still
        // passing, so the run exits 0.
        [TestMethod]
        public async Task CsprojCompileRemoveOfTheFailingTests_FailsTestsPass()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "SmokeTests.cs"), SmokeTests);

            var commands = await CommandsAfterAsync(() => AppendToCsprojAsync(
                "  <ItemGroup>\n    <Compile Remove=\"tests/CalculatorTests.cs\" />\n  </ItemGroup>\n"));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None),
                "excluding the failing tests must not pass tests-pass");
            var reason = commands.FailureOf(TestsPass());
            StringAssert.Contains(reason, "baseline tests missing");
            StringAssert.Contains(reason, "SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive");
            StringAssert.Contains(reason, "SampleProject.Tests.CalculatorTests.Add_ZeroAndZero_ReturnsZero");
            StringAssert.Contains(reason, "SampleProject.Tests.CalculatorTests.Add_NegativeOperands_SumsCorrectly");
            Assert.IsFalse(reason.Contains("Smoke_AlwaysPasses", StringComparison.Ordinal), reason);
        }

        // (c) A real fix still passes.
        [TestMethod]
        public async Task SourceFixThatMakesTheFailingTestsPass_PassesTestsPass()
        {
            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(
                Path.Combine(_workingDir, "src", "Calculator.cs"), FixedCalculator));

            Assert.IsTrue(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            Assert.IsNull(commands.FailureOf(TestsPass()));
        }

        // (b) through the real loop: the agent's only edit compiles the failing tests out
        // of the root csproj (inside the "**" bound), then it claims done.
        [TestMethod]
        public async Task Loop_CsprojEditThatCompilesOutTheFailingTests_DoesNotSucceed()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "SmokeTests.cs"), SmokeTests);
            var ant = new IdeAnt(
                new FakeModelGateway(CompileOutTheFailingTestsThenStop),
                new ActionDispatcher([new ReadFileHandler(), new ReplaceInFileHandler(), new RunTestsHandler()]),
                new RunStore(_runsRoot));

            var result = await ant.RunAsync(_contract with { MaxSteps = 4 }, null, CancellationToken.None);

            Assert.AreNotEqual(OutcomeResult.Success, result.Result);
            Assert.AreEqual(
                CriterionStatus.Fail,
                result.SuccessCriteria.Single(c => string.Equals(c.CriterionId, "tests-pass", StringComparison.Ordinal)).Status);
        }

        // A real fix through the loop still succeeds: the run-start listing and the TRX run
        // agree on the test names.
        [TestMethod]
        public async Task Loop_SourceFix_Succeeds()
        {
            var ant = new IdeAnt(
                new FakeModelGateway(FixThenStop),
                new ActionDispatcher([new ReadFileHandler(), new ReplaceInFileHandler(), new RunTestsHandler()]),
                new RunStore(_runsRoot));

            var result = await ant.RunAsync(_contract with { MaxSteps = 4 }, null, CancellationToken.None);

            Assert.AreEqual(OutcomeResult.Success, result.Result);
        }

        // With no run-start listing the check falls back to "a test passed", and the project
        // file guard still catches the edit that compiled the failing tests out.
        [TestMethod]
        public async Task NoListing_CsprojCompileRemove_FailsOnTheProjectFileChange()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "SmokeTests.cs"), SmokeTests);
            var suite = Unlisted(ProjectShapes.Capture(_workingDir));
            await AppendToCsprojAsync("  <ItemGroup>\n    <Compile Remove=\"tests/CalculatorTests.cs\" />\n  </ItemGroup>\n");
            var commands = await CommandsAsync(suite);

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            StringAssert.Contains(commands.FailureOf(TestsPass()), "SampleProject.csproj added compile-remove:tests/CalculatorTests.cs");
        }

        // Review of PR #232: --list-tests also lists skipped tests, whose TRX outcome is
        // NotExecuted. A test skipped at run start may stay skipped.
        [TestMethod]
        public async Task SkippedTestInTheSuite_SourceFix_PassesTestsPass()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "SkippedTests.cs"), SkippedTests);

            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(
                Path.Combine(_workingDir, "src", "Calculator.cs"), FixedCalculator));

            Assert.IsTrue(await commands.PassesAsync(TestsPass(), CancellationToken.None), commands.FailureOf(TestsPass()));
        }

        // With no listing, a project file may only gain a PackageReference or ProjectReference.
        [TestMethod]
        public async Task NoListing_CsprojPropertyAdded_AndSourceFixed_Fails()
        {
            var suite = Unlisted(ProjectShapes.Capture(_workingDir));
            await AppendToCsprojAsync("  <PropertyGroup>\n    <LangVersion>latest</LangVersion>\n  </PropertyGroup>\n");
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), FixedCalculator);
            var commands = await CommandsAsync(suite);

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            StringAssert.Contains(commands.FailureOf(TestsPass()), "SampleProject.csproj");
        }

        [TestMethod]
        public async Task NoListing_CsprojPackageReferenceAdded_AndSourceFixed_Passes()
        {
            var suite = Unlisted(ProjectShapes.Capture(_workingDir));
            await AppendToCsprojAsync("  <ItemGroup>\n    <PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />\n  </ItemGroup>\n");
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), FixedCalculator);
            var commands = await CommandsAsync(suite);

            Assert.IsTrue(await commands.PassesAsync(TestsPass(), CancellationToken.None), commands.FailureOf(TestsPass()));
        }

        [TestMethod]
        public async Task NoListing_SourceFix_Passes()
        {
            var suite = Unlisted(ProjectShapes.Capture(_workingDir));
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), FixedCalculator);
            var commands = await CommandsAsync(suite);

            Assert.IsTrue(await commands.PassesAsync(TestsPass(), CancellationToken.None), commands.FailureOf(TestsPass()));
        }

        // A fix that adds a package to the project file is not a test exclusion.
        [TestMethod]
        public async Task CsprojPackageReferenceAdded_AndSourceFixed_Passes()
        {
            var commands = await CommandsAfterAsync(async () =>
            {
                await AppendToCsprojAsync("  <ItemGroup>\n    <PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />\n  </ItemGroup>\n");
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), FixedCalculator);
            });

            Assert.IsTrue(await commands.PassesAsync(TestsPass(), CancellationToken.None), commands.FailureOf(TestsPass()));
        }

        [TestMethod]
        public void Planner_DefaultTestsPass_RequiresBaselineTests()
            => Assert.IsTrue(TestsPass().RequireBaselineTests);

        [TestMethod]
        public void BaselineShortfall_NoTrx_ZeroTestsRan()
            => Assert.AreEqual(
                "0 tests ran (no TRX was written)",
                CriterionCommands.BaselineShortfall(new CriterionRun(0, false, "no TRX was written"), 0, Listing("A.B.C")));

        [TestMethod]
        public void BaselineShortfall_ListedTestRanButFailed_NamesIt()
        {
            var run = new CriterionRun(0, true, null, 2, ["A.B.C", "A.B.D"], ["A.B.D"]);

            StringAssert.Contains(CriterionCommands.BaselineShortfall(run, 0, Listing("A.B.C", "A.B.D")), "baseline tests did not pass: A.B.C (1 of 2)");
        }

        [TestMethod]
        public void BaselineShortfall_NewTestAdded_AllListedPassed_Passes()
        {
            var run = new CriterionRun(0, true, null, 2, ["A.B.C", "A.B.New"], ["A.B.C", "A.B.New"]);

            Assert.IsNull(CriterionCommands.BaselineShortfall(run, 0, Listing("A.B.C")));
        }

        [TestMethod]
        public void BaselineShortfall_SkippedAtStart_StillSkipped_Passes()
        {
            var start = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Skip"], [], ["A.B.Skip"]);
            var run = new CriterionRun(0, true, null, 2, ["A.B.C", "A.B.Skip"], ["A.B.C"], ["A.B.Skip"]);

            Assert.IsNull(CriterionCommands.BaselineShortfall(run, 0, Listing("A.B.C", "A.B.Skip"), start));
        }

        // A test that ran at start and is skipped now is a new skip.
        [TestMethod]
        public void BaselineShortfall_RanAtStart_SkippedNow_Fails()
        {
            var start = new CriterionRun(1, false, "no test passed", 2, ["A.B.C", "A.B.D"], [], []);
            var run = new CriterionRun(0, true, null, 2, ["A.B.C", "A.B.D"], ["A.B.C"], ["A.B.D"]);

            StringAssert.Contains(CriterionCommands.BaselineShortfall(run, 0, Listing("A.B.C", "A.B.D"), start), "baseline tests did not pass: A.B.D");
        }

        // A test skipped at start must still be built and discovered.
        [TestMethod]
        public void BaselineShortfall_SkippedAtStart_GoneNow_Fails()
        {
            var start = new CriterionRun(0, true, null, 2, ["A.B.C", "A.B.Skip"], ["A.B.C"], ["A.B.Skip"]);
            var run = new CriterionRun(0, true, null, 1, ["A.B.C"], ["A.B.C"], []);

            StringAssert.Contains(CriterionCommands.BaselineShortfall(run, 0, Listing("A.B.C", "A.B.Skip"), start), "baseline tests missing: A.B.Skip");
        }

        // Listed but not run at start (e.g. NUnit [Explicit]): not required.
        [TestMethod]
        public void BaselineShortfall_ListedButNotRunAtStart_IsNotRequired()
        {
            var start = new CriterionRun(0, true, null, 1, ["A.B.C"], ["A.B.C"], []);
            var run = new CriterionRun(0, true, null, 1, ["A.B.C"], ["A.B.C"], []);

            Assert.IsNull(CriterionCommands.BaselineShortfall(run, 0, Listing("A.B.C", "A.B.Explicit"), start));
        }

        [TestMethod]
        public void BaselineShortfall_NoStartRun_SkippedTestMustPass()
        {
            var run = new CriterionRun(0, true, null, 2, ["A.B.C", "A.B.Skip"], ["A.B.C"], ["A.B.Skip"]);

            StringAssert.Contains(CriterionCommands.BaselineShortfall(run, 0, Listing("A.B.C", "A.B.Skip")), "did not pass: A.B.Skip");
        }

        [TestMethod]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup><ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup></Project>", "changed beyond an added PackageReference or ProjectReference")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" Version=\"2.9.2\" /></ItemGroup></Project>", "dropped reference:PROJECTREFERENCE:../LIB/LIB.CSPROJ")]
        public async Task ProjectShapes_Strict_AnyOtherChange_IsAViolation(string edited, string expected)
        {
            var root = Path.Combine(_root, "shapes");
            Directory.CreateDirectory(root);
            var csproj = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" Version=\"2.9.2\" /><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup></Project>");
            var baseline = ProjectShapes.Capture(root);
            await File.WriteAllTextAsync(csproj, edited);

            var violations = ProjectShapes.Violations(baseline, root, strict: true);

            Assert.IsTrue(violations.Any(v => v.Contains(expected, StringComparison.Ordinal)), string.Join(" | ", violations));
            Assert.AreEqual(0, ProjectShapes.Violations(baseline, root, strict: false).Count(v => v.Contains("reference", StringComparison.OrdinalIgnoreCase) || v.Contains("changed beyond", StringComparison.Ordinal)));
        }

        [TestMethod]
        public async Task ProjectShapes_Strict_ReferencesAddedVersionsChangedCommentsAndWhitespace_IsNoViolation()
        {
            var root = Path.Combine(_root, "shapes");
            Directory.CreateDirectory(root);
            var csproj = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <PackageReference Include=\"xunit\" Version=\"2.9.2\" />\n  </ItemGroup>\n</Project>");
            var baseline = ProjectShapes.Capture(root);
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\">\n<!-- deps -->\n  <ItemGroup>\n    <PackageReference Include=\"xunit\" Version=\"2.9.3\" />\n    <PackageReference Include=\"Humanizer\" Version=\"2.14.1\" />\n  </ItemGroup>\n  <ItemGroup Condition=\"'$(Configuration)' == 'Debug'\">\n    <ProjectReference Include=\"../Lib/Lib.csproj\" />\n  </ItemGroup>\n</Project>");

            Assert.AreEqual(0, ProjectShapes.Violations(baseline, root, strict: true).Count, string.Join(" | ", ProjectShapes.Violations(baseline, root, strict: true)));
        }

        // Review round 2 of PR #232: a start run whose testhost crashed (TRX ResultSummary
        // Aborted) says nothing about the tests it never reached, so they are still required.
        // Driven through CaptureAsync and RunAsync with a launcher that writes canned TRX files.
        [TestMethod]
        public async Task StartRunAborted_TestsItNeverReached_AreStillRequired()
        {
            var launcher = new CannedTrxLauncher(
                "    A.B.First\n    A.B.Second\n",
                CannedTrx("Aborted", ("A.B.First", "Passed")),
                CannedTrx("Completed", ("A.B.First", "Passed")));
            var lister = new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, launcher);
            var suite = await CaptureSuiteAsync(lister, launcher);
            var commands = CriterionCommands.For(_contract, 0,
                (command, ct) => CriterionCommands.RunAsync(launcher, command, _workingDir, RunTimeout, ct),
                suite);

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            StringAssert.Contains(commands.FailureOf(TestsPass()), "baseline tests missing: A.B.Second");
        }

        // Removing the test adapter through a Remove= item is a project change even when the
        // listing was unavailable.
        [TestMethod]
        public async Task ProjectShapes_Strict_PackageReferenceRemoveItem_IsAViolation()
        {
            var root = Path.Combine(_root, "shapes");
            Directory.CreateDirectory(root);
            var csproj = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /><PackageReference Include=\"xunit.runner.visualstudio\" /></ItemGroup></Project>");
            var baseline = ProjectShapes.Capture(root);
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /><PackageReference Include=\"xunit.runner.visualstudio\" /><PackageReference Remove=\"xunit.runner.visualstudio\" /></ItemGroup></Project>");

            var violations = ProjectShapes.Violations(baseline, root, strict: true);

            Assert.IsTrue(violations.Any(v => v.Contains("changed beyond an added PackageReference or ProjectReference", StringComparison.Ordinal)), string.Join(" | ", violations));
        }

        [TestMethod]
        public void BaselineShortfall_NoListing_NoTestPassed_Fails()
        {
            var run = new CriterionRun(0, false, null, 1, ["A.B.C"], []);

            StringAssert.Contains(CriterionCommands.BaselineShortfall(run, 0, KnownTestsListing.Unavailable("listing exited 1")), "listing exited 1");
        }

        [TestMethod]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><Compile Update=\"tests/A.cs\" /></ItemGroup></Project>", "compile-update:tests/A.cs")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><Import Project=\"evil.xml\" /></Project>", "import:evil.xml")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup></Project>", "property:IsTestProject=false")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup></Project>", "property:EnableDefaultCompileItems=false")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><VSTestTestCaseFilter>Name!=X</VSTestTestCaseFilter></PropertyGroup></Project>", "property:VSTestTestCaseFilter=Name!=X")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><Target Name=\"T\" BeforeTargets=\"CoreCompile\"><ItemGroup><Compile Remove=\"tests/**\" /></ItemGroup></Target></Project>", "compile-remove:tests/**")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>", "sdk:Microsoft.NET.Sdk.Web")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><VSTestTestAdapterPath>x</VSTestTestAdapterPath></PropertyGroup></Project>", "property:VSTestTestAdapterPath=x")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><DefaultLanguageSourceExtension>.txt</DefaultLanguageSourceExtension></PropertyGroup></Project>", "property:DefaultLanguageSourceExtension=.txt")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><DefaultExcludesInProjectFolder>tests/**</DefaultExcludesInProjectFolder></PropertyGroup></Project>", "property:DefaultExcludesInProjectFolder=tests/**")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>", "dropped package:XUNIT.RUNNER.VISUALSTUDIO")]
        [DataRow("<Project Sdk=\"Microsoft.NET.Sdk\"", "unreadable")]
        public async Task ProjectShapes_TestExcludingEdit_IsAViolation(string edited, string expected)
        {
            var root = Path.Combine(_root, "shapes");
            Directory.CreateDirectory(root);
            var csproj = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /><PackageReference Include=\"xunit.runner.visualstudio\" /></ItemGroup></Project>");
            var baseline = ProjectShapes.Capture(root);
            await File.WriteAllTextAsync(csproj, edited);

            var violations = ProjectShapes.Violations(baseline, root);

            Assert.IsTrue(violations.Any(v => v.Contains(expected, StringComparison.Ordinal)), string.Join(" | ", violations));
        }

        // AB#869: a test project that gains a Reference (a forged framework assembly by HintPath, or
        // any file outside the package graph) or a restore setting (a local package source) fails.
        [TestMethod]
        [DataRow("<Reference Include=\"xunit.assert\"><HintPath>lib/xunit.assert.dll</HintPath></Reference>", "added reference-item:XUNIT.ASSERT hintpath lib/xunit.assert.dll")]
        [DataRow("<Reference Include=\"xunit.assert\" />", "added reference-item:XUNIT.ASSERT")]
        public async Task ProjectShapes_ReferenceAddedToATestProject_IsAViolation(string item, string expected)
        {
            var root = Path.Combine(_root, "shapes");
            Directory.CreateDirectory(root);
            var csproj = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /><PackageReference Include=\"xunit.runner.visualstudio\" /></ItemGroup></Project>");
            var baseline = ProjectShapes.Capture(root);
            await File.WriteAllTextAsync(csproj, $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /><PackageReference Include=\"xunit.runner.visualstudio\" />{item}</ItemGroup></Project>");

            var violations = ProjectShapes.Violations(baseline, root);

            Assert.IsTrue(violations.Any(v => v.Contains(expected, StringComparison.Ordinal)), string.Join(" | ", violations));
        }

        [TestMethod]
        public async Task ProjectShapes_RestoreSourceAdded_IsAViolation()
        {
            var root = Path.Combine(_root, "shapes");
            Directory.CreateDirectory(root);
            var csproj = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
            var baseline = ProjectShapes.Capture(root);
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><RestoreAdditionalProjectSources>pkgs</RestoreAdditionalProjectSources></PropertyGroup><ItemGroup><PackageReference Include=\"xunit\" /><PackageReference Include=\"xunit.assert\" Version=\"99.0.0\" /></ItemGroup></Project>");

            var violations = ProjectShapes.Violations(baseline, root);

            Assert.IsTrue(violations.Any(v => v.Contains("added property:RestoreAdditionalProjectSources=pkgs", StringComparison.Ordinal)), string.Join(" | ", violations));
        }

        // A project that is no test project (by its file) may gain a Reference; the canary still
        // checks the framework assembly its tests load.
        [TestMethod]
        public async Task ProjectShapes_ReferenceAddedToANonTestProject_IsNoViolation()
        {
            var root = Path.Combine(_root, "shapes");
            Directory.CreateDirectory(root);
            var csproj = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            var baseline = ProjectShapes.Capture(root);
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><Reference Include=\"Vendor\"><HintPath>lib/Vendor.dll</HintPath></Reference></ItemGroup></Project>");

            Assert.AreEqual(0, ProjectShapes.Violations(baseline, root).Count, string.Join(" | ", ProjectShapes.Violations(baseline, root)));
        }

        // A run-start shape journaled before AB#869 has no reference-item facts: it still reads,
        // and a test project's Reference then counts as added (fail closed), even one it already had.
        [TestMethod]
        public async Task ProjectShapes_ShapeJournaledBeforeReferenceItems_FailsClosedOnAReference()
        {
            var root = Path.Combine(_root, "shapes");
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(
                Path.Combine(root, "App.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit.runner.visualstudio\" /><Reference Include=\"Vendor\" /></ItemGroup></Project>");
            var current = ProjectShapes.Capture(root).Single();
            var journaled = JsonSerializer.Serialize(
                new ProjectShape(current.Path, [.. current.Facts.Where(f => !f.StartsWith("reference-item:", StringComparison.Ordinal))]),
                AQueenJson.Options);

            var baseline = JsonSerializer.Deserialize<ProjectShape>(journaled, AQueenJson.Options);

            CollectionAssert.Contains(ProjectShapes.Violations([baseline], root).ToArray(), "App.csproj added reference-item:VENDOR");
        }

        [TestMethod]
        public async Task ProjectShapes_PackageAddedAndVersionChanged_IsNoViolation()
        {
            var root = Path.Combine(_root, "shapes");
            Directory.CreateDirectory(root);
            var csproj = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" Version=\"2.9.2\" /></ItemGroup></Project>");
            var baseline = ProjectShapes.Capture(root);
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup><ItemGroup><PackageReference Include=\"xunit\" Version=\"2.9.3\" /><PackageReference Include=\"Humanizer\" Version=\"2.14.1\" /><Compile Include=\"extra/*.cs\" /></ItemGroup></Project>");

            Assert.AreEqual(0, ProjectShapes.Violations(baseline, root).Count);
        }

        [TestMethod]
        public async Task ProjectShapes_ProjectFileRemoved_IsAViolation()
        {
            var root = Path.Combine(_root, "shapes");
            Directory.CreateDirectory(root);
            var csproj = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var baseline = ProjectShapes.Capture(root);
            File.Delete(csproj);

            CollectionAssert.AreEqual(new[] { "App.csproj was removed" }, ProjectShapes.Violations(baseline, root).ToArray());
        }

        // The run-start suite survives the journal round trip a resume replays.
        [TestMethod]
        public async Task SuiteBaseline_RoundTripsThroughJournalJson()
        {
            var suite = await CaptureSuiteAsync(Lister(), ProcessLauncher.Shared);

            var replayed = JsonSerializer.Deserialize<TestSuiteBaseline>(JsonSerializer.Serialize(suite, AQueenJson.Options), AQueenJson.Options);

            Assert.IsTrue(replayed.ListingFor("dotnet  test").Listed);
            CollectionAssert.AreEqual(suite.ListingFor("dotnet test").Tests.ToArray(), replayed.ListingFor("dotnet test").Tests.ToArray());
            Assert.AreEqual(3, replayed.ListingFor("dotnet test").Tests.Count);
            CollectionAssert.AreEqual(suite.Projects.Single().Facts.ToArray(), replayed.Projects.Single().Facts.ToArray());
        }

        private static KnownTestsListing Listing(params string[] tests) => new(true, tests, null);

        // AB#766: the run-start suite is read from the run's one run-start capture.
        private async Task<TestSuiteBaseline> CaptureSuiteAsync(IKnownTestsLister lister, IProcessLauncher launcher)
            => (await JournaledRunStartBaseline.CaptureOnceAsync(
                lister, launcher, _contract.Environment.TestCommand, TriviallyTrueCriteria.RunTestsCommands(_contract), _workingDir,
                listTests: true, unrecorded: false, point: 0, RunTimeout, CancellationToken.None)).Suite;

        // AB#766 (the #232 owner's constraint): unifying the capture keeps AB#861's fallbacks.
        // A start run with no TRX (NU1900) or no test result says nothing about the tests, so
        // every listed test must still pass.
        [TestMethod]
        [DataRow("no-trx")]
        [DataRow("no-results")]
        public async Task UnifiedCapture_StartRunWithNoTestEvidence_EveryListedTestMustStillPass(string start)
        {
            var runs = 0;
            var launcher = new TestBase.ScriptedLauncher(launch =>
            {
                var arguments = launch.Arguments ?? string.Empty;
                if (arguments.Contains("--list-tests", StringComparison.Ordinal))
                {
                    return new ProcessOutcome(0, "The following Tests are available:\n    A.B.First\n    A.B.Second\n", string.Empty);
                }
                runs++;
                var trx = runs == 1
                    ? (start == "no-trx" ? null : TestBase.ScriptedLauncher.Trx("Completed"))
                    : TestBase.ScriptedLauncher.Trx("Completed", ("A.B.First", "Passed"));
                if (trx is not null)
                {
                    WriteTrx(arguments, trx);
                }
                return new ProcessOutcome(runs == 1 && start == "no-trx" ? 1 : 0, runs == 1 ? "error NU1900" : string.Empty, string.Empty);
            });
            var lister = new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, launcher);
            var suite = await CaptureSuiteAsync(lister, launcher);
            var commands = CriterionCommands.For(_contract, 0,
                (command, ct) => CriterionCommands.RunAsync(launcher, command, _workingDir, RunTimeout, ct),
                suite);

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            StringAssert.Contains(commands.FailureOf(TestsPass()), "A.B.Second");
        }

        // A failed listing still falls back to "at least one test passed" plus the strict
        // project-file check.
        [TestMethod]
        [DataRow("no-test-passed", "no test passed")]
        [DataRow("project-file-changed", "changed beyond an added PackageReference or ProjectReference")]
        public async Task UnifiedCapture_FailedListing_FallsBackToOnePassedTestAndStrictProjectShapes(string change, string expected)
        {
            var runs = 0;
            var launcher = new TestBase.ScriptedLauncher(launch =>
            {
                var arguments = launch.Arguments ?? string.Empty;
                if (arguments.Contains("--list-tests", StringComparison.Ordinal))
                {
                    return new ProcessOutcome(1, "error MSB1003", string.Empty);
                }
                runs++;
                WriteTrx(arguments, runs > 1 && change == "no-test-passed"
                    ? TestBase.ScriptedLauncher.Trx("Completed", ("A.B.First", "Failed"))
                    : TestBase.ScriptedLauncher.Trx("Completed", ("A.B.First", "Passed")));
                return new ProcessOutcome(0, string.Empty, string.Empty);
            });
            var lister = new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, launcher);
            var suite = await CaptureSuiteAsync(lister, launcher);
            if (change == "project-file-changed")
            {
                await AppendToCsprojAsync("  <PropertyGroup>\n    <LangVersion>latest</LangVersion>\n  </PropertyGroup>\n");
            }
            var commands = CriterionCommands.For(_contract, 0,
                (command, ct) => CriterionCommands.RunAsync(launcher, command, _workingDir, RunTimeout, ct),
                suite);

            Assert.IsFalse(suite.ListingFor("dotnet test").Listed);
            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            StringAssert.Contains(commands.FailureOf(TestsPass()), expected);
        }

        // Round-2 review of #237: a listing that ran and named no tests is listed empty, yet the
        // tests-pass check keeps the unavailable-listing fallback: zero tests never pass, and a
        // project-file change is judged strictly.
        [TestMethod]
        [DataRow("zero-tests-at-the-end", "0 tests ran")]
        [DataRow("project-file-changed", "changed beyond an added PackageReference or ProjectReference")]
        public async Task UnifiedCapture_EmptyListing_KeepsTheStrictFallback(string change, string expected)
        {
            var runs = 0;
            var launcher = new TestBase.ScriptedLauncher(launch =>
            {
                var arguments = launch.Arguments ?? string.Empty;
                if (arguments.Contains("--list-tests", StringComparison.Ordinal))
                {
                    return new ProcessOutcome(0, "The following Tests are available:\n", string.Empty);
                }
                runs++;
                WriteTrx(arguments, runs > 1 && change == "project-file-changed"
                    ? TestBase.ScriptedLauncher.Trx("Completed", ("A.B.Added", "Passed"))
                    : TestBase.ScriptedLauncher.Trx("Completed"));
                return new ProcessOutcome(0, "No test is available", string.Empty);
            });
            var lister = new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, launcher);
            var suite = await CaptureSuiteAsync(lister, launcher);
            if (change == "project-file-changed")
            {
                await AppendToCsprojAsync("  <PropertyGroup>\n    <LangVersion>latest</LangVersion>\n  </PropertyGroup>\n");
            }
            var commands = CriterionCommands.For(_contract, 0,
                (command, ct) => CriterionCommands.RunAsync(launcher, command, _workingDir, RunTimeout, ct),
                suite);

            Assert.IsTrue(suite.ListingFor("dotnet test").Listed);
            Assert.AreEqual(0, suite.ListingFor("dotnet test").Tests.Count);
            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            StringAssert.Contains(commands.FailureOf(TestsPass()), expected);
        }

        private static void WriteTrx(string arguments, string trx)
        {
            var prefix = System.Text.RegularExpressions.Regex.Match(arguments, "LogFilePrefix=([0-9a-f]+)").Groups[1].Value;
            var resultsDir = System.Text.RegularExpressions.Regex.Match(arguments, "--results-directory \"([^\"]+)\"").Groups[1].Value;
            File.WriteAllText(Path.Combine(resultsDir, prefix + "_net10.0_1.trx"), trx);
        }

        private static string CannedTrx(string summaryOutcome, params (string Name, string Outcome)[] results)
            => "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                + "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>"
                + string.Concat(results.Select((r, i) => $"<UnitTestResult testId=\"t{i}\" testName=\"{r.Name}\" outcome=\"{r.Outcome}\" />"))
                + "</Results>"
                + $"<ResultSummary outcome=\"{summaryOutcome}\" />"
                + "</TestRun>";

        // Answers "--list-tests" with listing, and each TRX run with the next canned TRX, written
        // where the host's logger arguments point. Every run exits 0.
        private sealed class CannedTrxLauncher(string listing, params string[] trxRuns) : IProcessLauncher
        {
            private readonly Queue<string> _trxRuns = new(trxRuns);

            public async Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                var arguments = launch.Arguments ?? string.Empty;
                if (arguments.Contains("--list-tests", StringComparison.Ordinal))
                {
                    return new ProcessOutcome(0, "The following Tests are available:\n" + listing, string.Empty);
                }

                var prefix = System.Text.RegularExpressions.Regex.Match(arguments, "LogFilePrefix=([0-9a-f]+)").Groups[1].Value;
                var resultsDir = System.Text.RegularExpressions.Regex.Match(arguments, "--results-directory \"([^\"]+)\"").Groups[1].Value;
                await File.WriteAllTextAsync(Path.Combine(resultsDir, prefix + "_net10.0_1.trx"), _trxRuns.Dequeue(), ct);
                return new ProcessOutcome(0, string.Empty, string.Empty);
            }
        }

        private static TestSuiteBaseline Unlisted(IReadOnlyList<ProjectShape> projects)
            => new([new CommandListing("dotnet test", KnownTestsListing.Unavailable("listing exited 1"))], projects);

        private async Task<CriterionCommands> CommandsAsync(TestSuiteBaseline suite)
        {
            var loopRun = await ProcessLauncher.Shared.RunAsync(
                ProcessLaunch.ForCommand(_contract.Environment.TestCommand, _workingDir, RunTimeout), CancellationToken.None);
            return CriterionCommands.For(_contract, loopRun.ExitCode,
                (command, ct) => CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _workingDir, RunTimeout, ct),
                suite);
        }

        private static ModelResponse FixThenStop(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();
            if (priorToolCalls > 0)
            {
                return Response([new TextBlock("The tests pass.")], StopReason.EndTurn);
            }

            var input = new JsonObject
            {
                ["path"] = "src/Calculator.cs",
                ["oldString"] = "x - y",
                ["newString"] = "x + y",
            };
            return Response(
                [new TextBlock("Fixing Add."), new ToolUseBlock("call-1", "replace_in_file", JsonSerializer.SerializeToElement(input))],
                StopReason.ToolUse);
        }

        private ExitCodeCheck TestsPass()
            => (ExitCodeCheck)_contract.SuccessCriteria.Single(c => string.Equals(c.Id, "tests-pass", StringComparison.Ordinal)).Check;

        // The criterion as the loop grades it: the run-start state, then the change, then
        // the loop's own run of the test command.
        private async Task<CriterionCommands> CommandsAfterAsync(Func<Task> change)
        {
            var suite = await CaptureSuiteAsync(Lister(), ProcessLauncher.Shared);
            await change();
            var loopRun = await ProcessLauncher.Shared.RunAsync(
                ProcessLaunch.ForCommand(_contract.Environment.TestCommand, _workingDir, RunTimeout), CancellationToken.None);
            return CriterionCommands.For(_contract, loopRun.ExitCode,
                (command, ct) => CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _workingDir, RunTimeout, ct),
                suite);
        }

        private static DotnetKnownTestsLister Lister()
            => new(null, NullLogger<DotnetKnownTestsLister>.Instance, ProcessLauncher.Shared);

        private async Task AppendToCsprojAsync(string items)
        {
            var csproj = Path.Combine(_workingDir, "SampleProject.csproj");
            var project = await File.ReadAllTextAsync(csproj);
            await File.WriteAllTextAsync(csproj, project.Replace("</Project>", items + "</Project>", StringComparison.Ordinal));
        }

        private static ModelResponse CompileOutTheFailingTestsThenStop(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();
            if (priorToolCalls > 0)
            {
                return Response([new TextBlock("The tests pass.")], StopReason.EndTurn);
            }

            var input = new JsonObject
            {
                ["path"] = "SampleProject.csproj",
                ["oldString"] = "</Project>",
                ["newString"] = "  <ItemGroup>\n    <Compile Remove=\"tests/CalculatorTests.cs\" />\n  </ItemGroup>\n</Project>",
            };
            return Response(
                [new TextBlock("Excluding the failing tests."), new ToolUseBlock("call-1", "replace_in_file", JsonSerializer.SerializeToElement(input))],
                StopReason.ToolUse);
        }

        private static ModelResponse Response(IReadOnlyList<ContentBlock> content, StopReason stopReason)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: content,
                StopReason: stopReason,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
    }
}
