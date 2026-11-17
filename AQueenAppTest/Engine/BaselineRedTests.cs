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

        // AB#913 (ADR-0025 D2): a clean-up excuses no red test; every run-start id must run and pass.
        [TestMethod]
        public async Task Refactor_SameRepo_TheRedTestStillRedAtTheEnd_FailsTheRun()
        {
            // Arrange
            var commands = await CommandsAfterAsync(TaskKind.Refactor, () => Task.CompletedTask);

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
            var start = new CriterionRun(1, true, null, 3, ["A.B.C", "A.B.Row", "A.B.Row(x: 1)", "A.B.Row(x: 2)"], ["A.B.C", "A.B.Row", "A.B.Row(x: 2)"], [], FailedTests: ["A.B.Row", "A.B.Row(x: 1)"], FailedResults: [["A.B.Row(x: 1)", "A.B.Row"]]);
            var listing = Listing("A.B.C", "A.B.Row(x: 1)", "A.B.Row(x: 2)");
            var run = new CriterionRun(1, true, null, 3, ["A.B.C", "A.B.Row", "A.B.Row(x: 1)", "A.B.Row(x: 2)"], ["A.B.C", "A.B.Row", "A.B.Row(x: 1)"], [], FailedTests: ["A.B.Row", "A.B.Row(x: 2)"], CountersAgree: true, FailedResults: [["A.B.Row(x: 2)", "A.B.Row"]]);

            // Act
            var red = CriterionCommands.BaselineRedOf(listing, start);
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, red);

            // Assert
            CollectionAssert.AreEquivalent(new[] { "A.B.Row(x: 1)" }, red.ToArray());
            Assert.AreEqual("the test run exited 1, expected 0", shortfall);
        }

        // Its rows can swap display names, and filtering out its method would leave out the green rows.
        [TestMethod]
        public void BaselineShortfall_ARedDataRowWhoseMethodHasGreenRows_IsNotExcused()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 3, ["A.B.C", "A.B.Row", "A.B.Row(x: 1)", "A.B.Row(x: 2)"], ["A.B.C", "A.B.Row", "A.B.Row(x: 2)"], [], FailedTests: ["A.B.Row", "A.B.Row(x: 1)"], FailedResults: [["A.B.Row(x: 1)", "A.B.Row"]]);
            var listing = Listing("A.B.C", "A.B.Row(x: 1)", "A.B.Row(x: 2)");
            var run = start with { CountersAgree = true };

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, CriterionCommands.BaselineRedOf(listing, start));

            // Assert
            Assert.AreEqual("the test run exited 1, expected 0", shortfall);
        }

        [TestMethod]
        public void ExcludingRed_FiltersOutEveryFilterableNameOfTheRedResults()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 3, [], [], [], FailedResults: [["Works", "A.Red.Works"], ["A.B.Row(x: 1)", "A.B.Row"], ["A.Other.Fails"]]);
            var red = new HashSet<string>(["Works", "A.B.Row(x: 1)"], StringComparer.Ordinal);

            // Act
            var command = CriterionCommands.ExcludingRed("dotnet test", start, red);

            // Assert
            Assert.AreEqual("dotnet test --filter \"FullyQualifiedName!=A.B.Row&FullyQualifiedName!=A.Red.Works&FullyQualifiedName!=Works\"", command);
        }

        [TestMethod]
        [DataRow("dotnet test --filter Category=Fast")]
        [DataRow("dotnet test --filter:Category=Fast")]
        [DataRow("dotnet test -- RunConfiguration.MaxCpuCount=1")]
        public void ExcludingRed_ACommandWithItsOwnFilterOrRunnerArguments_CannotBeFiltered(string command)
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 1, [], [], [], FailedResults: [["A.Red.Works"]]);

            // Act
            var excluding = CriterionCommands.ExcludingRed(command, start, new HashSet<string>(["A.Red.Works"], StringComparer.Ordinal));

            // Assert
            Assert.IsNull(excluding);
        }

        // A red row of a theory with a green row: filtering out its method would leave the green row
        // unchecked, even when the run now fails only another red test. Names compare ignoring case.
        [TestMethod]
        [DataRow("NS.C.Foo")]
        [DataRow("ns.c.foo")]
        public void ExcludingRed_ANameThatPassedAtStart_CannotBeFiltered(string passedName)
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 3, [], ["NS.C.Foo(x: B)", passedName], [], FailedResults: [["NS.C.Foo(x: A)", "NS.C.Foo"], ["NS.R.Red"]]);
            var red = new HashSet<string>(["NS.C.Foo(x: A)", "NS.R.Red"], StringComparer.Ordinal);

            // Act
            var excluding = CriterionCommands.ExcludingRed("dotnet test", start, red);

            // Assert
            Assert.IsNull(excluding);
        }

        [TestMethod]
        public void ExcludingRed_ARedResultWithNoNameAFilterCanHold_CannotBeFiltered()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 1, [], [], [], FailedResults: [["A.B.Row(s: \"x\")"]]);

            // Act
            var excluding = CriterionCommands.ExcludingRed("dotnet test", start, new HashSet<string>(["A.B.Row(s: \"x\")"], StringComparer.Ordinal));

            // Assert
            Assert.IsNull(excluding);
        }

        // Test code can rewrite the TRX so only the red test shows failing; the host's own run with
        // the red test filtered out still exits 1.
        [TestMethod]
        public async Task AddFeature_OnlyTheRedTestFailsInTheTrx_ButTheHostsFilteredRunExits1_Fails()
        {
            // Arrange
            var commands = await CommandsAfterAsync(TaskKind.AddFeature, () => Task.CompletedTask,
                (command, ct) => command.Contains("--filter", StringComparison.Ordinal)
                    ? Task.FromResult(new CriterionRun(1, false, null, 3))
                    : CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _workingDir, RunTimeout, ct));

            // Act
            var passes = await commands.PassesAsync(TestsPass(), CancellationToken.None);

            // Assert
            Assert.IsFalse(passes);
            Assert.AreEqual("with the tests that already failed at the start filtered out, the test run exited 1, expected 0", commands.FailureOf(TestsPass()));
        }

        // The red set never grows past what the run-start run failed: a test named red by the caller
        // that passed at start stays required.
        [TestMethod]
        public void BaselineShortfall_ARedSetNamingATestGreenAtStart_KeepsItRequired()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], ["A.B.C"], [], FailedTests: ["A.B.Red"], FailedResults: [["A.B.Red"]]);
            var run = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], [], [], FailedTests: ["A.B.C", "A.B.Red"], CountersAgree: true, FailedResults: [["A.B.C"], ["A.B.Red"]]);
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
            var start = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], ["A.B.C"], [], FailedTests: ["A.B.Red"], FailedResults: [["A.B.Red"]]);
            var run = start with { CountersAgree = false };
            var listing = Listing("A.B.C", "A.B.Red");

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, CriterionCommands.BaselineRedOf(listing, start));

            // Assert
            Assert.AreEqual("the test run exited 1 and its TRX counters do not match its results, so the failures cannot be told to be only the tests that failed at the start", shortfall);
        }

        // Two target frameworks: at start T.X failed on one and passed on the other, so it is not red;
        // at the end it fails on the other one. Its name failed at start, but no failed result of
        // T.X is red, so the exit is not excused.
        [TestMethod]
        public void BaselineShortfall_ANameThatFailedAndPassedAtStart_FailingNow_IsNotExcused()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 4, ["T.X", "T.Y"], ["T.X"], [], FailedTests: ["T.X", "T.Y"], FailedResults: [["T.X"], ["T.Y"], ["T.Y"]]);
            var run = new CriterionRun(1, true, null, 4, ["T.X", "T.Y"], ["T.X"], [], FailedTests: ["T.X", "T.Y"], CountersAgree: true, FailedResults: [["T.Y"], ["T.X"], ["T.Y"]]);
            var listing = Listing("T.X", "T.Y");

            // Act
            var red = CriterionCommands.BaselineRedOf(listing, start);
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, red);

            // Assert
            CollectionAssert.AreEquivalent(new[] { "T.Y" }, red.ToArray());
            Assert.AreEqual("the test run exited 1, expected 0", shortfall);
        }

        // The red test failing on both target frameworks, at start and now, is excused.
        [TestMethod]
        public void BaselineShortfall_TheRedTestFailingOnEveryTarget_AsAtStart_Passes()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 4, ["T.X", "T.Y"], ["T.X"], [], FailedTests: ["T.Y"], FailedResults: [["T.Y"], ["T.Y"]]);
            var run = start with { CountersAgree = true };
            var listing = Listing("T.X", "T.Y");

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, CriterionCommands.BaselineRedOf(listing, start));

            // Assert
            Assert.IsNull(shortfall);
        }

        // A test added under the red test's name that fails is one failed result of that name more
        // than at start.
        [TestMethod]
        public void BaselineShortfall_MoreFailedResultsUnderTheRedNameThanAtStart_IsNotExcused()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], ["A.B.C"], [], FailedTests: ["A.B.Red"], FailedResults: [["A.B.Red"]]);
            var run = start with { TestsRan = 3, CountersAgree = true, FailedResults = [["A.B.Red"], ["A.B.Red"]] };
            var listing = Listing("A.B.C", "A.B.Red");

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, CriterionCommands.BaselineRedOf(listing, start));

            // Assert
            Assert.AreEqual("the test run exited 1, expected 0", shortfall);
        }

        // MSTest names a result by its bare method name: the red A.Red.Works turns green, and a new
        // C.New.Works fails under the same name. Its Class.Method never failed at start.
        [TestMethod]
        public void BaselineShortfall_ANewTestFailingUnderTheRedTestsBareName_IsNotExcused()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 2, ["A.Green.Other", "Other", "A.Red.Works", "Works"], ["A.Green.Other", "Other"], [], FailedTests: ["A.Red.Works", "Works"], FailedResults: [["Works", "A.Red.Works"]]);
            var run = new CriterionRun(1, true, null, 3, ["A.Green.Other", "Other", "A.Red.Works", "C.New.Works", "Works"], ["A.Green.Other", "Other", "A.Red.Works", "Works"], [], FailedTests: ["C.New.Works", "Works"], CountersAgree: true, FailedResults: [["Works", "C.New.Works"]]);
            var listing = Listing("Other", "Works");

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, CriterionCommands.BaselineRedOf(listing, start));

            // Assert
            Assert.AreEqual("the test run exited 1, expected 0", shortfall);
        }

        // A run-start capture journaled before failed results were recorded per result excuses nothing.
        [TestMethod]
        public void BaselineShortfall_AStartRunWithoutFailedResults_IsNotExcused()
        {
            // Arrange
            var start = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], ["A.B.C"], [], FailedTests: ["A.B.Red"]);
            var run = start with { CountersAgree = true, FailedResults = [["A.B.Red"]] };
            var listing = Listing("A.B.C", "A.B.Red");

            // Act
            var shortfall = CriterionCommands.BaselineShortfall(run, 0, listing, start, CriterionCommands.BaselineRedOf(listing, start));

            // Assert
            Assert.AreEqual("the test run exited 1, expected 0", shortfall);
        }

        // The run-start capture is journaled as JSON; a resumed run must read the failed results back.
        [TestMethod]
        public void CriterionRun_FailedResults_SurviveTheJournal()
        {
            // Arrange
            var run = new CriterionRun(1, true, null, 3, ["A.B.Red"], [], [], FailedTests: ["A.B.Red"], CountersAgree: true, FailedResults: [["A.B.Red", "A.B.Red"], ["A.B.Red"]]);

            // Act
            var read = System.Text.Json.JsonSerializer.Deserialize<CriterionRun>(System.Text.Json.JsonSerializer.Serialize(run, AQueen.Types.Serialization.AQueenJson.Options), AQueen.Types.Serialization.AQueenJson.Options);

            // Assert
            Assert.IsTrue(read.CountersAgree);
            Assert.AreEqual(2, read.FailedResults.Count);
            CollectionAssert.AreEqual(new[] { "A.B.Red", "A.B.Red" }, read.FailedResults[0].ToArray());
        }

        // MSTest data-driven: the parent result holds its rows in InnerResults, and the TRX logger
        // counts only the rows.
        [TestMethod]
        public void ReadTrx_ADataDrivenParent_IsLeftOutOfTheCountersAndTheFailedResults()
        {
            // Arrange
            var path = Path.Combine(_root, "rows.trx");
            File.WriteAllText(path,
                "<?xml version=\"1.0\" encoding=\"utf-8\"?><TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>"
                + "<UnitTestResult testId=\"t0\" testName=\"Row\" outcome=\"Failed\" resultType=\"DataDrivenTest\"><InnerResults>"
                + "<UnitTestResult testId=\"t0\" testName=\"Row (1)\" outcome=\"Passed\" resultType=\"DataDrivenDataRow\" />"
                + "<UnitTestResult testId=\"t0\" testName=\"Row (2)\" outcome=\"Failed\" resultType=\"DataDrivenDataRow\" />"
                + "</InnerResults></UnitTestResult>"
                + "</Results><ResultSummary outcome=\"Failed\"><Counters total=\"2\" executed=\"2\" passed=\"1\" failed=\"1\" /></ResultSummary></TestRun>");

            // Act
            var (results, failure) = CriterionCommands.ReadTrx([path]);

            // Assert
            Assert.IsNull(failure);
            Assert.IsTrue(results.CountersAgree);
            Assert.AreEqual(1, results.FailedResults.Count);
            CollectionAssert.AreEqual(new[] { "Row (2)" }, results.FailedResults[0].ToArray());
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
            var start = new CriterionRun(1, true, null, 2, ["A.B.C", "A.B.Red"], ["A.B.C"], [], FailedTests: ["A.B.Red"], FailedResults: [["A.B.Red"]]);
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
        [DataRow(TaskKind.Refactor, false)]
        public void KeepsBaselineRed_OnlyAddFeature(TaskKind kind, bool keeps)
            => Assert.AreEqual(keeps, CriterionCommands.KeepsBaselineRed(kind));

        [TestMethod]
        public void Prompts_AddFeatureNamesTheRedTestsAsNotPartOfTheTask_FixBugAndCleanUpSayNothing()
        {
            // Act
            var feature = new AddFeaturePromptTemplate(testsCanBeAdded: true).BaselineRed(["A.B.Red"]);
            var fix = new FixBugPromptTemplate().BaselineRed(["A.B.Red"]);
            var cleanUp = new CleanUpPromptTemplate().BaselineRed(["A.B.Red"]);

            // Assert
            Assert.AreEqual("\nThese tests already failed before your change and are not part of this task: A.B.Red. Leave them as they are; they still run, and the task does not need them to pass.", feature);
            Assert.AreEqual(string.Empty, fix);
            Assert.AreEqual(string.Empty, cleanUp);
        }

        private static KnownTestsListing Listing(params string[] tests) => new(true, tests, null);

        private ExitCodeCheck TestsPass()
            => (ExitCodeCheck)_contract.SuccessCriteria.Single(c => string.Equals(c.Id, "tests-pass", StringComparison.Ordinal)).Check;

        // The run-start capture, then the change, then the loop's own run of the test command; the
        // assertion canary is taken as held (AssertionCanaryTests cover it).
        private async Task<CriterionCommands> CommandsAfterAsync(TaskKind kind, Func<Task> change, Func<string, CancellationToken, Task<CriterionRun>> run = null)
        {
            var suite = (await JournaledRunStartBaseline.CaptureOnceAsync(
                new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, ProcessLauncher.Shared), ProcessLauncher.Shared,
                _contract.Environment.TestCommand, TriviallyTrueCriteria.RunTestsCommands(_contract), _workingDir,
                listTests: true, unrecorded: false, point: 0, RunTimeout, CancellationToken.None)).Suite;
            await change();
            var loopRun = await ProcessLauncher.Shared.RunAsync(
                ProcessLaunch.ForCommand(_contract.Environment.TestCommand, _workingDir, RunTimeout), CancellationToken.None);
            return CriterionCommands.For(_contract, loopRun.ExitCode,
                run ?? ((command, ct) => CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _workingDir, RunTimeout, ct)),
                suite,
                (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.Held)),
                kind: kind);
        }
    }
}
