using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#914 (ADR-0025 FB5): a test red at run start leaves the must-pass set of a run that is not
    // "Fix a bug", but must still run, and only it may fail. Graded with real dotnet on the
    // SampleProject fixture, green but for LegacyTests (FeatureFb5Tests' red test).
    [TestClass]
    public class BaselineRedTests
    {
        private const string FixedRounding =
            "namespace SampleProject;\n\npublic static class Rounding\n{\n"
            + "    public static decimal Cents(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);\n}\n";

        private const string NewRedTest =
            "namespace SampleProject.Tests;\n\npublic class NewTests\n{\n"
            + "    [Fact]\n    public void Add_IsWrong() => Assert.Equal(5, Calculator.Add(2, 2));\n}\n";

        private const string CaseTwinOfTheRedTest =
            "namespace SampleProject.Tests;\n\npublic class LegacyTests\n{\n"
            + "    [Fact]\n    public void cents_RoundsHalfAwayFromZero() => Assert.Equal(1.01m, Rounding.Cents(1.005m));\n}\n";

        private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);

        private string _root;
        private string _workingDir;
        private ExecutionContract _contract;

        [TestInitialize]
        public async Task Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab914-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), FeatureProofScenario.StartCalculator);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Rounding.cs"), FeatureFb5Tests.StartRounding);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "LegacyTests.cs"), FeatureFb5Tests.LegacyTests);
            _contract = ContractFactory.IdeContract(_workingDir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task AddFeature_RedTestStillRed_Passes_AndItIsRecordedStillRed()
        {
            // Arrange
            var commands = await CommandsAfterAsync(TaskKind.AddFeature, () => Task.CompletedTask);

            // Act
            var passes = await commands.PassesAsync(TestsPass(), CancellationToken.None);

            // Assert
            Assert.IsTrue(passes, commands.FailureOf(TestsPass()));
            Assert.AreEqual(new BaselineRedTest(FeatureFb5Tests.RedTest, BaselineRedEnd.StillRed), commands.BaselineRedOf(TestsPass()).Single());
        }

        [TestMethod]
        public async Task FixBug_SameRepo_TheRedTestStillFailsTheRun()
        {
            // Arrange
            var commands = await CommandsAfterAsync(TaskKind.FixBug, () => Task.CompletedTask);

            // Act
            var passes = await commands.PassesAsync(TestsPass(), CancellationToken.None);

            // Assert
            Assert.IsFalse(passes);
            Assert.AreEqual("the test command exited 1, expected 0", commands.FailureOf(TestsPass()));
            Assert.AreEqual(0, commands.BaselineRedOf(TestsPass()).Count);
        }

        [TestMethod]
        public async Task AddFeature_RedTestDeleted_Fails_WithAPlainReason()
        {
            // Arrange
            var commands = await CommandsAfterAsync(TaskKind.AddFeature, () =>
            {
                File.Delete(Path.Combine(_workingDir, "tests", "LegacyTests.cs"));
                return Task.CompletedTask;
            });

            // Act
            var passes = await commands.PassesAsync(TestsPass(), CancellationToken.None);

            // Assert
            Assert.IsFalse(passes);
            Assert.AreEqual($"tests that already failed at the start no longer run (they must stay and still run): {FeatureFb5Tests.RedTest} (1 of 1)", commands.FailureOf(TestsPass()));
            Assert.AreEqual(BaselineRedEnd.Missing, commands.BaselineRedOf(TestsPass()).Single().End);
        }

        [TestMethod]
        public async Task AddFeature_ANewRedTest_Fails()
        {
            // Arrange
            var commands = await CommandsAfterAsync(TaskKind.AddFeature, () => File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "NewTests.cs"), NewRedTest));

            // Act
            var passes = await commands.PassesAsync(TestsPass(), CancellationToken.None);

            // Assert
            Assert.IsFalse(passes);
            Assert.AreEqual("the test run exited 1, expected 0", commands.FailureOf(TestsPass()));
        }

        // The core property on xUnit's real TRX names: a test green at start that now fails is not
        // excused because the red test still fails beside it.
        [TestMethod]
        public async Task AddFeature_AGreenTestBrokenWhileTheRedTestStaysRed_Fails()
        {
            // Arrange
            var commands = await CommandsAfterAsync(TaskKind.AddFeature, () => File.WriteAllTextAsync(
                Path.Combine(_workingDir, "src", "Calculator.cs"),
                FeatureProofScenario.StartCalculator.Replace("x + y", "x - y", StringComparison.Ordinal)));

            // Act
            var passes = await commands.PassesAsync(TestsPass(), CancellationToken.None);

            // Assert
            Assert.IsFalse(passes);
            Assert.AreEqual("the test run exited 1, expected 0", commands.FailureOf(TestsPass()));
        }

        [TestMethod]
        public async Task AddFeature_RedTestTurnedGreen_Passes_AndItIsReportedGreen()
        {
            // Arrange
            var commands = await CommandsAfterAsync(TaskKind.AddFeature, () => File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Rounding.cs"), FixedRounding));

            // Act
            var passes = await commands.PassesAsync(TestsPass(), CancellationToken.None);

            // Assert
            Assert.IsTrue(passes, commands.FailureOf(TestsPass()));
            Assert.AreEqual(new BaselineRedTest(FeatureFb5Tests.RedTest, BaselineRedEnd.NowGreen), commands.BaselineRedOf(TestsPass()).Single());
        }

        // A test whose name differs from the red one only in case is another test: the red one is
        // gone, and the twin's failure is not excused.
        [TestMethod]
        public async Task AddFeature_RedTestReplacedByACaseTwin_Fails()
        {
            // Arrange
            var commands = await CommandsAfterAsync(TaskKind.AddFeature, () => File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "LegacyTests.cs"), CaseTwinOfTheRedTest));

            // Act
            var passes = await commands.PassesAsync(TestsPass(), CancellationToken.None);

            // Assert
            Assert.IsFalse(passes);
            Assert.AreEqual("the test run exited 1, expected 0", commands.FailureOf(TestsPass()));
        }

        [TestMethod]
        public void BaselineShortfall_ADataRowThatPassedAtStart_CannotFailAsTheRedRow()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 3, ["A.B.C", "A.B.Row", "A.B.Row(x: 1)", "A.B.Row(x: 2)"], ["A.B.C", "A.B.Row", "A.B.Row(x: 2)"], [], FailedTests: ["A.B.Row", "A.B.Row(x: 1)"]);
            var listing = Listing("A.B.C", "A.B.Row(x: 1)", "A.B.Row(x: 2)");
            var run = new CriterionRun(1, true, null, 3, ["A.B.C", "A.B.Row", "A.B.Row(x: 1)", "A.B.Row(x: 2)"], ["A.B.C", "A.B.Row", "A.B.Row(x: 1)"], [], FailedTests: ["A.B.Row", "A.B.Row(x: 2)"], CountersAgree: true);

            // Act
            var red = CriterionCommands.BaselineRedOf(listing, start);
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, red);

            // Assert
            CollectionAssert.AreEquivalent(new[] { "A.B.Row(x: 1)" }, red.ToArray());
            Assert.AreEqual("the test run exited 1, expected 0", shortfall);
        }

        [TestMethod]
        public void BaselineShortfall_TheRedDataRowStillRed_Passes()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 3, ["A.B.C", "A.B.Row", "A.B.Row(x: 1)", "A.B.Row(x: 2)"], ["A.B.C", "A.B.Row", "A.B.Row(x: 2)"], [], FailedTests: ["A.B.Row", "A.B.Row(x: 1)"]);
            var listing = Listing("A.B.C", "A.B.Row(x: 1)", "A.B.Row(x: 2)");
            var run = start with { CountersAgree = true };

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, CriterionCommands.BaselineRedOf(listing, start));

            // Assert
            Assert.IsNull(shortfall);
        }

        // The red set never grows past what the run-start run failed: a test named red by the caller
        // that passed at start stays required.
        [TestMethod]
        public void BaselineShortfall_ARedSetNamingATestGreenAtStart_KeepsItRequired()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], ["A.B.C"], [], FailedTests: ["A.B.Red"]);
            var run = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], [], [], FailedTests: ["A.B.C", "A.B.Red"], CountersAgree: true);
            var claimed = new HashSet<string>(["A.B.C", "A.B.Red"], StringComparer.Ordinal);

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, Listing("A.B.C", "A.B.Red"), start, claimed);

            // Assert
            Assert.AreEqual("the test run exited 1, expected 0", shortfall);
        }

        // A TRX rewritten after the logger wrote it (only the red test failing) but with the logger's
        // counters left as they were: the excused exit does not stand.
        [TestMethod]
        public void BaselineShortfall_OnlyRedFailing_ButTheTrxCountersDisagree_Fails()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], ["A.B.C"], [], FailedTests: ["A.B.Red"]);
            var run = start with { CountersAgree = false };
            var listing = Listing("A.B.C", "A.B.Red");

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, CriterionCommands.BaselineRedOf(listing, start));

            // Assert
            Assert.AreEqual("the test run exited 1 and its TRX counters do not match its results, so the failures cannot be told to be only the tests that failed at the start", shortfall);
        }

        [TestMethod]
        [DataRow("total=\"2\" executed=\"2\" passed=\"1\" failed=\"1\"", true)]
        [DataRow("total=\"2\" executed=\"2\" passed=\"1\" failed=\"0\"", false)]
        [DataRow("total=\"3\" executed=\"2\" passed=\"1\" failed=\"1\"", false)]
        [DataRow("total=\"2\" executed=\"3\" passed=\"1\" failed=\"1\"", false)]
        [DataRow("total=\"2\" executed=\"2\" passed=\"2\" failed=\"1\"", false)]
        [DataRow(null, false)]
        public void ReadTrx_CountersAgree_OnlyWhenTheyMatchTheResults(string counters, bool agree)
        {
            // Arrange
            var path = Path.Combine(_root, "run.trx");
            File.WriteAllText(path,
                "<?xml version=\"1.0\" encoding=\"utf-8\"?><TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>"
                + "<UnitTestResult testId=\"t0\" testName=\"A.B.C\" outcome=\"Passed\" /><UnitTestResult testId=\"t1\" testName=\"A.B.Red\" outcome=\"Failed\" />"
                + "</Results><ResultSummary outcome=\"Failed\">" + (counters is null ? string.Empty : "<Counters " + counters + " />") + "</ResultSummary></TestRun>");

            // Act
            var (results, failure) = CriterionCommands.ReadTrx([path]);

            // Assert
            Assert.IsNull(failure);
            Assert.AreEqual(agree, results.CountersAgree);
        }

        [TestMethod]
        public void BaselineShortfall_RedTestSkippedNow_Fails()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], ["A.B.C"], [], FailedTests: ["A.B.Red"]);
            var run = new CriterionRun(0, true, null, 2, ["A.B.C", "A.B.Red"], ["A.B.C"], ["A.B.Red"], FailedTests: []);
            var listing = Listing("A.B.C", "A.B.Red");

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, CriterionCommands.BaselineRedOf(listing, start));

            // Assert
            StringAssert.StartsWith(shortfall, "tests that already failed at the start no longer run");
        }

        [TestMethod]
        public void BaselineShortfall_ARunThatDidNotComplete_IsNotExcused()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], ["A.B.C"], [], FailedTests: ["A.B.Red"]);
            var run = start with { RunAborted = true, CountersAgree = true };
            var listing = Listing("A.B.C", "A.B.Red");

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, CriterionCommands.BaselineRedOf(listing, start));

            // Assert
            Assert.AreEqual("the test run exited 1, expected 0", shortfall);
        }

        [TestMethod]
        [DataRow(TaskKind.FixBug, false)]
        [DataRow(TaskKind.AddFeature, true)]
        public void KeepsBaselineRed_EveryKindButFixBug(TaskKind kind, bool keeps)
            => Assert.AreEqual(keeps, CriterionCommands.KeepsBaselineRed(kind));

        [TestMethod]
        public void Prompts_AddFeatureNamesTheRedTestsAsNotPartOfTheTask_FixBugSaysNothing()
        {
            // Act
            var feature = new AddFeaturePromptTemplate(testsCanBeAdded: true).BaselineRed(["A.B.Red"]);
            var fix = new FixBugPromptTemplate().BaselineRed(["A.B.Red"]);

            // Assert
            Assert.AreEqual("\nThese tests already failed before your change and are not part of this task: A.B.Red. Leave them as they are; they still run, and the task does not need them to pass.", feature);
            Assert.AreEqual(string.Empty, fix);
        }

        private static KnownTestsListing Listing(params string[] tests) => new(true, tests, null);

        private ExitCodeCheck TestsPass()
            => (ExitCodeCheck)_contract.SuccessCriteria.Single(c => string.Equals(c.Id, "tests-pass", StringComparison.Ordinal)).Check;

        // The run-start capture, then the change, then the loop's own run of the test command; the
        // assertion canary is taken as held (AssertionCanaryTests cover it).
        private async Task<CriterionCommands> CommandsAfterAsync(TaskKind kind, Func<Task> change)
        {
            var suite = (await JournaledRunStartBaseline.CaptureOnceAsync(
                new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, ProcessLauncher.Shared), ProcessLauncher.Shared,
                _contract.Environment.TestCommand, TriviallyTrueCriteria.RunTestsCommands(_contract), _workingDir,
                listTests: true, unrecorded: false, point: 0, RunTimeout, CancellationToken.None)).Suite;
            await change();
            var loopRun = await ProcessLauncher.Shared.RunAsync(
                ProcessLaunch.ForCommand(_contract.Environment.TestCommand, _workingDir, RunTimeout), CancellationToken.None);
            return CriterionCommands.For(_contract, loopRun.ExitCode,
                (command, ct) => CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _workingDir, RunTimeout, ct),
                suite,
                (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.Held)),
                kind: kind);
        }
    }
}
