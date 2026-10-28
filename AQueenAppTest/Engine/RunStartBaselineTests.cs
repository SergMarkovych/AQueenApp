using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types.Configurations;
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
    // AB#766 (ADR-0022 Phase 5 precondition): the run-start capture is one TRX run of the test
    // command plus the test ids listed then, journaled once per capture point. The compiler
    // reads only that data (trigger 1); IdeAnt's initial observe and the tests-pass baseline
    // (AB#861) read the same capture.
    [TestClass]
    public class RunStartBaselineTests
    {
        private const string TestCommand = "dotnet test";
        private const string LatentBugIntent = "Fix the latent overflow in Calc.Add";
        private const string RegressionIntent = "Fix Calc.Add for negative numbers and add a regression test for it.";
        private const string AddPositive = "Calc.Tests.CalcTests.Add_Positive";
        private const string AddZero = "Calc.Tests.CalcTests.Add_Zero";

        private string _runsRoot;

        [TestInitialize]
        public void Setup() => _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-rsb-{Guid.NewGuid():N}");

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_runsRoot, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (IOException)
            {
            }
        }

        // --- compiler: trigger 1 over the real baseline shape ---

        [TestMethod]
        public async Task SuiteGreen_ANewRegressionTestTheListingLacks_BindsTheGoal_Compiles()
        {
            // Retrieve
            var draft = AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), NewRegressionTest("dotnet test --filter NegativeAdd"));
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(draft));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, RegressionIntent, Captured(exitCode: 0)).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task SuiteGreen_AFilterOverListedTests_AlreadyPasses_Clarifies()
        {
            // Retrieve
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(FilterDraft("dotnet test --filter CalcTests")));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, LatentBugIntent, Captured(exitCode: 0)).ConfigureAwait(false);

            // Assert
            var clarify = AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
            Assert.IsTrue(clarify.Questions.Any(q => q.Contains("'calc-tests'", StringComparison.Ordinal)), string.Join(" | ", clarify.Questions));
        }

        // Finding 1: a run_tests check the baseline does not name exactly is unproven, not unknown-and-let-through.
        [TestMethod]
        [DataRow("dotnet test --no-build")]
        [DataRow("dotnet test -v q")]
        [DataRow("Dotnet test")]
        public async Task SuiteGreen_AnInexactSuiteCommand_IsNotLetThrough_Clarifies(string command)
        {
            // Retrieve
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(FilterDraft(command)));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, LatentBugIntent, Captured(exitCode: 0)).ConfigureAwait(false);

            // Assert
            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        [TestMethod]
        public void TestBaseline_MatchesCommandsCaseInsensitively_LikeTheRunTestsBound()
        {
            // Retrieve
            var baseline = TestBaseline.FromExitCodes(new Dictionary<string, int>(StringComparer.Ordinal) { [TestCommand] = 0 });

            // Capture
            var verdict = baseline.Verdict(new ExitCodeCheck("Dotnet   TEST", 0));

            // Assert
            Assert.AreEqual(BaselineVerdict.Green, verdict);
        }

        // Finding 2: a red suite says nothing about one filter's tests without their run-start outcomes.
        [TestMethod]
        public async Task SuiteRed_AFilterWithoutPerTestOutcomes_FailsClosed_Clarifies()
        {
            // Retrieve
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(FilterDraft("dotnet test --filter CalcTests")));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, "Make the failing Calc tests pass", Captured(exitCode: 1)).ConfigureAwait(false);

            // Assert
            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        [TestMethod]
        public async Task SuiteRed_AFilterOverAnotherFailure_WhoseTestPassedAtStart_Clarifies()
        {
            // Retrieve: Add_Zero fails at start; Add_Positive, the only test the filter runs, passes.
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(FilterDraft("dotnet test --filter Add_Positive")));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, LatentBugIntent, Captured(exitCode: 1, passed: [AddPositive], failed: [AddZero])).ConfigureAwait(false);

            // Assert
            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        [TestMethod]
        public async Task SuiteRed_AFilterOverATestThatFailedAtStart_BindsTheGoal_Compiles()
        {
            // Retrieve
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(FilterDraft("dotnet test --filter Add_Zero")));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, "Make the failing Add_Zero test pass", Captured(exitCode: 1, passed: [AddPositive], failed: [AddZero])).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        // Finding 3: a new test's filter the host cannot read is sent back, never compiled.
        [TestMethod]
        [DataRow("dotnet test --filter \"Category=Regression\"")]
        [DataRow("dotnet test --filter \"(FullyQualifiedName~NegativeAdd)\"")]
        [DataRow("dotnet test --filter \"FullyQualifiedName!=Calc.Tests.Other\"")]
        public async Task NewTest_WithAnUndecidableFilter_IsSentBackForRepair(string command)
        {
            // Retrieve
            var gateway = AmbiguityTriggerTests.Sequence(
                AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), NewRegressionTest(command)),
                AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), NewRegressionTest("dotnet test --filter NegativeAdd")));
            var compiler = ContractCompilerTests.NewCompiler(gateway.Gateway);

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, RegressionIntent, Captured(exitCode: 0)).ConfigureAwait(false);

            // Assert
            var contract = ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
            Assert.AreEqual(2, gateway.Requests.Count, "the undecidable filter was sent back once");
            Assert.AreEqual("dotnet test --filter NegativeAdd", ((ExitCodeCheck)contract.SuccessCriteria.Single(c => c.Id == "negative-add-regression-test").Check).Command);
        }

        [TestMethod]
        public async Task BaselineUnavailable_NothingBindsTheGoal_FailsClosed_Clarifies()
        {
            // Retrieve
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(ContractCompilerTests.ValidDraft()));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, "Make the failing parser tests pass", Unavailable()).ConfigureAwait(false);

            // Assert
            var clarify = AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
            Assert.IsTrue(clarify.Questions.Any(q => q.Contains("could not be read", StringComparison.Ordinal)), string.Join(" | ", clarify.Questions));
        }

        [TestMethod]
        public async Task BaselineUnavailable_AHarnessPinnedCriterionBindsTheGoal_Compiles()
        {
            // Retrieve
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(ContractCompilerTests.ValidDraft()));
            var context = Unavailable() with { PinnedCriteria = [AmbiguityTriggerTests.ReferencePin()] };

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, "Make the failing parser tests pass", context).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task BaselineUnavailable_ANewRegressionTestTheListingLacks_BindsTheGoal_Compiles()
        {
            // Retrieve
            var draft = AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), NewRegressionTest("dotnet test --filter NegativeAdd"));
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(draft));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, RegressionIntent, Unavailable()).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        // --- a repo with no tests (round-2 review of #237) ---

        [TestMethod]
        public async Task NoTestsAtStart_ANewTestFilter_CannotPassBeforeTheWork_BindsTheGoal_Compiles()
        {
            // Retrieve
            var draft = AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), NewRegressionTest("dotnet test --filter NegativeAdd"));
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(draft));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, RegressionIntent, NoTests()).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task NoTestsAtStart_APlainSuiteRun_PassesOnNothing_Clarifies()
        {
            // Retrieve
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(ContractCompilerTests.ValidDraft()));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, "Add tests to this untested repo", NoTests()).ConfigureAwait(false);

            // Assert
            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        // An empty listing needs positive evidence of no tests: the list header with no entry, or
        // no test project in the working dir. Exit 0 with no header and a test project present is
        // an output the host cannot read, so it is Unavailable (fail closed).
        [TestMethod]
        [DataRow(0, "The following Tests are available:\n", "src/Calc/Calc.csproj", true)]
        [DataRow(0, "  Calc -> C:\\src\\Calc\\bin\\Calc.dll\n", "src/Calc/Calc.csproj", true)]
        [DataRow(0, "  Calc.Tests -> C:\\src\\Calc.Tests\\bin\\Calc.Tests.dll\n", "src/Calc.Tests/Calc.Tests.csproj", false)]
        [DataRow(0, "  Calc -> C:\\src\\Calc\\bin\\Calc.dll\n", "tests/Calc/Calc.csproj", false)]
        [DataRow(0, "  Calc -> C:\\src\\Calc\\bin\\Calc.dll\n", "Calc.csproj|<PackageReference Include=\"xunit\" />", false)]
        [DataRow(1, "error MSB1003: Specify a project or solution file.", "src/Calc/Calc.csproj", false)]
        public async Task Lister_ListsEmpty_OnlyOnPositiveEvidenceOfNoTests(int exitCode, string stdout, string project, bool listed)
        {
            // Retrieve
            var workingDir = WorkingDirWith(project);
            var lister = new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, ScriptedLauncher.Exits(exitCode, stdout));

            // Capture
            var listing = await lister.ListAsync(TestCommand, workingDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(listed, listing.Listed, listing.Failure);
            Assert.AreEqual(0, listing.Tests.Count);
        }

        [TestMethod]
        public async Task NoTestsAtStart_AFilterThatIsNotANewTest_IsRepairedWithTheRealReason()
        {
            // Retrieve
            var gateway = AmbiguityTriggerTests.Sequence(
                FilterDraft("dotnet test --filter CalcTests"),
                AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), NewRegressionTest("dotnet test --filter NegativeAdd")));
            var compiler = ContractCompilerTests.NewCompiler(gateway.Gateway);
            var context = NoTests() with { KnownTestsUnavailable = true };

            // Capture
            await AmbiguityTriggerTests.CompileAsync(compiler, RegressionIntent, context).ConfigureAwait(false);

            // Assert
            var repairPrompt = JsonSerializer.Serialize(gateway.Requests[1].Messages, AQueenJson.Options);
            StringAssert.Contains(repairPrompt, "has no tests yet");
            Assert.IsFalse(repairPrompt.Contains("could not be listed", StringComparison.Ordinal), repairPrompt);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(8)]
        public async Task Capture_NoTestsAtStart_IsListedEmpty_ButNeverGreenOrRed(int exitCode)
        {
            // Retrieve: VSTest exits 0 when no test is available; Microsoft.Testing.Platform exits 8.
            var runStore = new RunStore(_runsRoot);
            var launcher = ScriptedLauncher.Suite(exitCode, "No test is available");

            // Capture
            var snapshot = await Seam(runStore, launcher).CaptureAsync(Ulid.New(), TestCommand, [TestCommand], _runsRoot, point: 0, listTests: true, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(snapshot.NoTestsAtStart);
            Assert.IsFalse(snapshot.Captured, "zero tests run is no evidence the suite is green or red");
            Assert.AreEqual(BaselineVerdict.Unknown, snapshot.ToTestBaseline().Verdict(new ExitCodeCheck(TestCommand, 0)));
        }

        // --- the seam: one capture per point, replayed ---

        [TestMethod]
        public async Task Capture_RunsTheSuiteOnce_AndEveryLaterCallReplaysTheSameSnapshot()
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var runId = Ulid.New();
            var launcher = ScriptedLauncher.Suite(1, "Failed: 1", (AddPositive, "Passed"), (AddZero, "Failed"));
            var throwing = ScriptedLauncher.Throws(new InvalidOperationException("a second test run"));

            // Capture
            var captured = await Seam(runStore, launcher).CaptureAsync(runId, TestCommand, [TestCommand], _runsRoot, point: 0, listTests: true, CancellationToken.None).ConfigureAwait(false);
            var replayed = await Seam(runStore, throwing).CaptureAsync(runId, TestCommand, [TestCommand], _runsRoot, point: null, listTests: true, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(captured.Captured, captured.Failure);
            Assert.AreEqual(captured.ExitCode, replayed.ExitCode);
            Assert.AreEqual(captured.Output, replayed.Output);
            CollectionAssert.AreEqual(new[] { AddPositive, AddZero }, replayed.TestIds.ToArray());
            CollectionAssert.AreEqual(new[] { AddZero }, replayed.FailedTests.ToArray());
            Assert.AreEqual(BaselineVerdict.Red, replayed.ToTestBaseline().TestVerdict(AddZero));
            Assert.AreEqual(BaselineVerdict.Green, replayed.ToTestBaseline().TestVerdict(AddPositive));
            Assert.AreEqual(1, launcher.SuiteRuns);
            Assert.AreEqual(1, launcher.Listings);
            Assert.AreEqual(0, throwing.Commands.Count);
        }

        [TestMethod]
        public async Task Capture_CommandsComeFromTheTestCommandAndTheRunTestsBound_OneRunEach()
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var launcher = ScriptedLauncher.Suite(1, "Failed: 1", (AddZero, "Failed"));
            var standIn = ScriptedLauncher.Exits(0, ".NET 10");

            // Capture
            await Seam(runStore, launcher).CaptureAsync(Ulid.New(), "dotnet  test", [TestCommand], _runsRoot, point: 0, listTests: true, CancellationToken.None).ConfigureAwait(false);
            var plain = await Seam(runStore, standIn).CaptureAsync(Ulid.New(), "dotnet --version", [TestCommand], _runsRoot, point: 0, listTests: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, launcher.SuiteRuns, "the test command and the bound are one command, run once");
            CollectionAssert.AreEqual(new[] { "dotnet --version" }, standIn.Commands.ToArray(), "a test command outside the bound runs plainly, as before");
            Assert.AreEqual(0, plain.ExitCode);
        }

        [TestMethod]
        public async Task Capture_TimedOut_IsNotCaptured_AndStaysSoOnReplay()
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var runId = Ulid.New();

            // Capture
            var captured = await Seam(runStore, ScriptedLauncher.TimesOut()).CaptureAsync(runId, TestCommand, [TestCommand], _runsRoot, point: 0, listTests: true, CancellationToken.None).ConfigureAwait(false);
            var replayed = await Seam(runStore, ScriptedLauncher.Throws(new InvalidOperationException("a second test run"))).CaptureAsync(runId, TestCommand, [TestCommand], _runsRoot, point: null, listTests: true, CancellationToken.None).ConfigureAwait(false);

            // Assert
            foreach (var snapshot in new[] { captured, replayed })
            {
                Assert.IsFalse(snapshot.Captured);
                StringAssert.Contains(snapshot.Failure, "timed out");
                Assert.IsFalse(snapshot.ToTestBaseline().IsCaptured, "a run that did not finish is never green or red");
                Assert.AreEqual(-1, snapshot.ExitCode, "IdeAnt still observes what the launcher reported");
            }
        }

        // Finding 4: red only when the TRX holds a Failed result; a failed listing is never red.
        [TestMethod]
        [DataRow("exit-without-a-failed-test")]
        [DataRow("exit-without-a-trx")]
        [DataRow("aborted")]
        [DataRow("failed-listing")]
        public async Task Capture_ANonZeroExitWithoutTestEvidence_IsUnavailable_NotRed(string shape)
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var launcher = shape switch
            {
                "exit-without-a-failed-test" => ScriptedLauncher.Suite(1, "error MSB4181", (AddPositive, "Passed")),
                "exit-without-a-trx" => ScriptedLauncher.Exits(1, "error NU1900"),
                "aborted" => ScriptedLauncher.Suite(() => (1, "Test host crashed", "Aborted", new[] { (AddZero, "Failed") })),
                _ => ScriptedLauncher.Suite(1, "Failed: 1", (AddZero, "Failed")),
            };
            IKnownTestsLister lister = shape == "failed-listing"
                ? new FixedTestsLister(KnownTestsListing.Unavailable("listing exited 1"))
                : new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, launcher);

            // Capture
            var snapshot = await new JournaledRunStartBaseline(runStore, launcher, lister, TimeSpan.FromMinutes(1))
                .CaptureAsync(Ulid.New(), TestCommand, [TestCommand], _runsRoot, point: 0, listTests: true, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.IsFalse(snapshot.Captured, $"{shape}: {snapshot.Failure}");
            Assert.AreEqual(BaselineVerdict.Unknown, snapshot.ToTestBaseline().Verdict(new ExitCodeCheck(TestCommand, 0)));
            Assert.AreEqual(1, snapshot.ExitCode);
        }

        [TestMethod]
        [DataRow("{\"exitCode\":-1,\"trimmedOutput\":\"x\"}", -1)]
        [DataRow("{\"exitCode\":1,\"trimmedOutput\":\"x\"}", 1)]
        public async Task Capture_ALegacyVerifyEntry_ReplaysForTheAnt_ButIsUnavailableForTriggerOne(string verify, int exitCode)
        {
            // Retrieve: a run journaled before AB#766 wrote IdeAnt's step-0 "verify" (no TimedOut field).
            var runStore = new RunStore(_runsRoot);
            var runId = Ulid.New();
            await runStore.AppendActivityAsync(new ActivityJournalEntry(runId, 0, "verify", verify, DateTimeOffset.UnixEpoch), CancellationToken.None).ConfigureAwait(false);
            var launcher = ScriptedLauncher.Throws(new InvalidOperationException("a new start run"));

            // Capture
            var replayed = await Seam(runStore, launcher).CaptureAsync(runId, TestCommand, [TestCommand], _runsRoot, point: null, listTests: true, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(replayed.Captured, "a legacy entry has no listing or TRX, so it is never red");
            Assert.AreEqual(exitCode, replayed.ExitCode);
            Assert.AreEqual("x", replayed.Output);
            Assert.IsFalse(replayed.Suite.ListingFor(TestCommand).Listed, "the suite of a run started before the capture is unrecorded");
            Assert.AreEqual(0, launcher.Commands.Count);
        }

        [TestMethod]
        public async Task Capture_WritesOnlyTheCanonicalKey_AndKeepsTheHostsTrxPathOutOfTheOutput()
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var runId = Ulid.New();
            var launcher = ScriptedLauncher.Suite(1, "Failed!  - Failed: 1", (AddZero, "Failed"));

            // Capture
            var snapshot = await Seam(runStore, launcher).CaptureAsync(runId, TestCommand, [TestCommand], _runsRoot, point: 0, listTests: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var journal = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(new[] { (0, "test-suite-baseline") }, journal.Select(e => (e.StepNumber, e.Kind)).ToArray());
            Assert.AreEqual("Failed!  - Failed: 1", snapshot.Output, "the observation reads as a run without the host's logger");
            Assert.AreEqual(0, launcher.Listings, "nothing is listed when it was not asked for");
        }

        // --- IdeAnt reads the capture ---

        [TestMethod]
        public async Task IdeAnt_AfterTheCompileCapturedTheBaseline_ObservesThatRun_AndRunsNoSecondTestRun()
        {
            // Retrieve: the Live compile captured the baseline; then IdeAnt starts on the same run.
            var runStore = new RunStore(_runsRoot);
            var workingDir = WorkingDir();
            var runId = Ulid.New();
            var contract = new Planner().Plan("make the failing test pass", workingDir, runId) with { FailureConditions = [], MaxSteps = 1 };
            await Seam(runStore, ScriptedLauncher.Suite(1, "COMPILE-TIME-BASELINE", (AddZero, "Failed")))
                .CaptureAsync(runId, contract.Environment.TestCommand, TriviallyTrueCriteria.RunTestsCommands(contract), workingDir, point: 0, listTests: true, CancellationToken.None)
                .ConfigureAwait(false);
            var antLauncher = ScriptedLauncher.Suite(0, "A SECOND RUN");
            var gateway = new FirstPromptGateway();

            // Capture
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Ant(gateway, runStore, antLauncher).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(gateway.FirstPrompt, "COMPILE-TIME-BASELINE");
            Assert.IsFalse(gateway.FirstPrompt.Contains("A SECOND RUN", StringComparison.Ordinal));
            Assert.AreEqual(0, antLauncher.Commands.Count, "IdeAnt's initial observe replays the compile's test run");
        }

        [TestMethod]
        public async Task IdeAnt_ResumingARunJournaledBeforeTheUpgrade_ReadsItsLegacyVerify_AndRunsNoNewStartRun()
        {
            // Retrieve: a pre-upgrade journal (ADR-0021 paused or in-flight run): the step-0 file
            // baseline and "verify", and nothing under the canonical key.
            var runStore = new RunStore(_runsRoot);
            var workingDir = WorkingDir();
            var runId = Ulid.New();
            var contract = new Planner().Plan("make the failing test pass", workingDir, runId) with { FailureConditions = [], MaxSteps = 1 };
            await runStore.AppendActivityAsync(new ActivityJournalEntry(runId, 0, "baseline", "{}", DateTimeOffset.UnixEpoch), CancellationToken.None).ConfigureAwait(false);
            await runStore.AppendActivityAsync(new ActivityJournalEntry(runId, 0, "verify", "{\"exitCode\":1,\"trimmedOutput\":\"LEGACY-OBSERVATION\"}", DateTimeOffset.UnixEpoch), CancellationToken.None).ConfigureAwait(false);
            var antLauncher = ScriptedLauncher.Suite(0, "A NEW START RUN");
            var gateway = new FirstPromptGateway();

            // Capture
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Ant(gateway, runStore, antLauncher).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(gateway.FirstPrompt, "LEGACY-OBSERVATION");
            Assert.AreEqual(0, antLauncher.Commands.Count, "the resumed run is not re-baselined on its edited tree");
            var journal = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsFalse(journal.Any(e => e.Kind == "test-suite-baseline"), "a legacy run keeps its legacy record");
        }

        private static JournaledRunStartBaseline Seam(RunStore runStore, ScriptedLauncher launcher)
            => new(runStore, launcher, new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, launcher), TimeSpan.FromMinutes(1));

        private static IdeAnt Ant(FirstPromptGateway gateway, RunStore runStore, ScriptedLauncher launcher)
            => new(
                gateway, new ActionDispatcher([]), runStore, TimeProvider.System,
                new AllowAllApprovalGate(), new ApprovalOptions(), new Business.Run.StubRunInputAwaiter(), TimeSpan.FromMinutes(1),
                processLauncher: launcher,
                knownTestsLister: new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, launcher));

        // "path" or "path|<project body>": one project file under a fresh working dir.
        private string WorkingDirWith(string project)
        {
            var parts = project.Split('|');
            var workingDir = Path.Combine(_runsRoot, "repo-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(workingDir, parts[0]);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" + (parts.Length > 1 ? parts[1] : string.Empty) + "</ItemGroup></Project>");
            return workingDir;
        }

        private string WorkingDir()
        {
            var workingDir = Path.Combine(_runsRoot, "work");
            Directory.CreateDirectory(workingDir);
            return workingDir;
        }

        private static CompileContext Captured(int exitCode, IReadOnlyList<string> passed = null, IReadOnlyList<string> failed = null)
            => CompileContext.Default with
            {
                Baseline = TestBaseline.FromRun(new Dictionary<string, int>(StringComparer.Ordinal) { [TestCommand] = exitCode }, passed, failed),
                KnownTests = [AddPositive, AddZero],
            };

        private static CompileContext NoTests()
            => CompileContext.Default with
            {
                BaselineUnavailable = true,
                NoTestsAtStart = true,
            };

        private static CompileContext Unavailable()
            => CompileContext.Default with
            {
                BaselineUnavailable = true,
                KnownTests = [AddPositive, AddZero],
            };

        private static JsonObject FilterDraft(string command)
            => AmbiguityTriggerTests.Draft(ContractCompilerTests.Criterion("calc-tests", "the Calc tests pass", ContractCompilerTests.ExitCodeCheck(command, 0)));

        private static JsonObject NewRegressionTest(string command)
            => ContractCompilerTests.Criterion(
                "negative-add-regression-test",
                "the new regression test for negative Add passes",
                ContractCompilerTests.ExitCodeCheck(command, 0));

        // Records the first model prompt, then stops the run (so nothing launches after it).
        private sealed class FirstPromptGateway : App.Engine.ModelGateway.IModelGateway
        {
            public string FirstPrompt { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                FirstPrompt ??= JsonSerializer.Serialize(request.Messages, AQueenJson.Options);
                throw new InvalidOperationException("stop after the first prompt");
            }
        }
    }
}
