using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.TestBase;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#766 (ADR-0022 Phase 5 precondition): the run-start test baseline is one run of the plain
    // test command plus the test ids listed then, journaled once per run. The compiler reads only
    // that data (trigger 1); IdeAnt's initial verify replays the same run.
    [TestClass]
    public class RunStartBaselineTests
    {
        private const string TestCommand = "dotnet test";
        private const string RegressionIntent = "Fix Calc.Add for negative numbers and add a regression test for it.";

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
            var draft = AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), NewRegressionTest());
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
            var draft = AmbiguityTriggerTests.Draft(
                ContractCompilerTests.Criterion("calc-tests", "the Calc tests pass", ContractCompilerTests.ExitCodeCheck("dotnet test --filter CalcTests", 0)));
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(draft));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, "Fix the latent overflow in Calc.Add", Captured(exitCode: 0)).ConfigureAwait(false);

            // Assert
            var clarify = AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
            Assert.IsTrue(clarify.Questions.Any(q => q.Contains("'calc-tests'", StringComparison.Ordinal)), string.Join(" | ", clarify.Questions));
        }

        [TestMethod]
        public async Task SuiteRed_AFilterOverListedTests_IsNotReadAsGreen_Compiles()
        {
            // Retrieve
            var draft = AmbiguityTriggerTests.Draft(
                ContractCompilerTests.Criterion("calc-tests", "the Calc tests pass", ContractCompilerTests.ExitCodeCheck("dotnet test --filter CalcTests", 0)));
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(draft));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, "Make the failing Calc tests pass", Captured(exitCode: 1)).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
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
            Assert.IsTrue(clarify.Questions.Any(q => q.Contains("did not finish", StringComparison.Ordinal)), string.Join(" | ", clarify.Questions));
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
            var draft = AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), NewRegressionTest());
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(draft));

            // Capture
            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, RegressionIntent, Unavailable()).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        // --- the seam: one capture per run, replayed ---

        [TestMethod]
        public async Task Capture_RunsTheTestsOnce_AndEveryLaterCallReplaysTheSameSnapshot()
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var runId = Ulid.New();
            var launcher = ScriptedLauncher.Exits(1, "Failed: 1");
            var lister = new FixedTestsLister("Calc.Tests.CalcTests.Add_Positive");
            var first = new JournaledRunStartBaseline(runStore, launcher, lister, TimeSpan.FromMinutes(1));
            var later = new JournaledRunStartBaseline(runStore, ScriptedLauncher.Throws(new InvalidOperationException("a second test run")), null, TimeSpan.FromMinutes(1));

            // Capture
            var captured = await first.CaptureAsync(runId, TestCommand, _runsRoot, listTests: true, CancellationToken.None).ConfigureAwait(false);
            var replayed = await later.CaptureAsync(runId, TestCommand, _runsRoot, listTests: true, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(captured.Captured);
            Assert.AreEqual(captured.ExitCode, replayed.ExitCode);
            Assert.AreEqual(captured.Output, replayed.Output);
            CollectionAssert.AreEqual(captured.TestIds.ToArray(), replayed.TestIds.ToArray());
            Assert.IsTrue(replayed.TestsListed);
            Assert.AreEqual(BaselineVerdict.Red, replayed.ToTestBaseline().Verdict(new ExitCodeCheck(TestCommand, 0)));
            Assert.AreEqual(1, launcher.Commands.Count);
            Assert.AreEqual(1, lister.Commands.Count);
        }

        [TestMethod]
        public async Task Capture_TimedOut_IsNotCaptured_AndStaysSoOnReplay()
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var runId = Ulid.New();
            var baseline = new JournaledRunStartBaseline(runStore, ScriptedLauncher.TimesOut(), null, TimeSpan.FromMinutes(1));
            var later = new JournaledRunStartBaseline(runStore, ScriptedLauncher.Throws(new InvalidOperationException("a second test run")), null, TimeSpan.FromMinutes(1));

            // Capture
            var captured = await baseline.CaptureAsync(runId, TestCommand, _runsRoot, listTests: false, CancellationToken.None).ConfigureAwait(false);
            var replayed = await later.CaptureAsync(runId, TestCommand, _runsRoot, listTests: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            foreach (var snapshot in new[] { captured, replayed })
            {
                Assert.IsFalse(snapshot.Captured);
                StringAssert.Contains(snapshot.Failure, "timed out");
                Assert.IsFalse(snapshot.ToTestBaseline().IsCaptured, "a run that did not finish is never green or red");
                Assert.AreEqual(-1, snapshot.ExitCode, "IdeAnt still observes what the launcher reported");
            }
        }

        [TestMethod]
        public async Task Capture_WritesIdeAntsVerifyShape_SoAnOffRunsJournalIsUnchanged()
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var runId = Ulid.New();
            var baseline = new JournaledRunStartBaseline(runStore, ScriptedLauncher.Exits(1, "out"), null, TimeSpan.FromMinutes(1));

            // Capture
            await baseline.CaptureAsync(runId, TestCommand, _runsRoot, listTests: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var journal = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var entry = journal.Single();
            Assert.AreEqual((0, "verify"), (entry.StepNumber, entry.Kind), "no listing when it was not asked for");
            Assert.AreEqual("{\"exitCode\":1,\"trimmedOutput\":\"out\"}", entry.ResultJson);
        }

        [TestMethod]
        public async Task Capture_ReplaysAVerifyEntryJournaledBeforeTheSeamExisted()
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var runId = Ulid.New();
            await runStore.AppendActivityAsync(
                new ActivityJournalEntry(runId, 0, "verify", "{\"exitCode\":1,\"trimmedOutput\":\"x\"}", DateTimeOffset.UnixEpoch),
                CancellationToken.None).ConfigureAwait(false);
            var launcher = ScriptedLauncher.Exits(0);
            var baseline = new JournaledRunStartBaseline(runStore, launcher, null, TimeSpan.FromMinutes(1));

            // Capture
            var replayed = await baseline.CaptureAsync(runId, TestCommand, _runsRoot, listTests: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(replayed.Captured);
            Assert.AreEqual(1, replayed.ExitCode);
            Assert.AreEqual("x", replayed.Output);
            Assert.AreEqual(0, launcher.Commands.Count);
        }

        [TestMethod]
        public async Task IdeAnt_AfterTheCompileCapturedTheBaseline_ObservesThatRun_AndRunsNoSecondTestRun()
        {
            // Retrieve: the Live compile captured the baseline; then IdeAnt starts on the same run.
            var runStore = new RunStore(_runsRoot);
            var workingDir = Path.Combine(_runsRoot, "work");
            Directory.CreateDirectory(workingDir);
            var runId = Ulid.New();
            var contract = new Planner().Plan("make the failing test pass", workingDir, runId) with { SuccessCriteria = [], FailureConditions = [], MaxSteps = 1 };
            await new JournaledRunStartBaseline(runStore, ScriptedLauncher.Exits(1, "COMPILE-TIME-BASELINE"), null, TimeSpan.FromMinutes(1))
                .CaptureAsync(runId, contract.Environment.TestCommand, workingDir, listTests: true, CancellationToken.None)
                .ConfigureAwait(false);
            var antLauncher = ScriptedLauncher.Exits(0, "A SECOND RUN");
            var gateway = new FirstPromptGateway();
            var ant = new IdeAnt(
                gateway, new ActionDispatcher([]), runStore, TimeProvider.System,
                new AllowAllApprovalGate(), new ApprovalOptions(), new Business.Run.StubRunInputAwaiter(), TimeSpan.FromMinutes(1),
                processLauncher: antLauncher);

            // Capture
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ant.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(gateway.FirstPrompt, "COMPILE-TIME-BASELINE");
            Assert.IsFalse(gateway.FirstPrompt.Contains("A SECOND RUN", StringComparison.Ordinal));
            Assert.AreEqual(0, antLauncher.Commands.Count, "IdeAnt's initial verify replays the compile's test run");
        }

        private static CompileContext Captured(int exitCode)
            => CompileContext.Default with
            {
                Baseline = TestBaseline.FromExitCodes(new Dictionary<string, int>(StringComparer.Ordinal) { [TestCommand] = exitCode }),
                KnownTests = ["Calc.Tests.CalcTests.Add_Positive", "Calc.Tests.CalcTests.Add_Zero"],
            };

        private static CompileContext Unavailable()
            => CompileContext.Default with
            {
                BaselineUnavailable = true,
                KnownTests = ["Calc.Tests.CalcTests.Add_Positive", "Calc.Tests.CalcTests.Add_Zero"],
            };

        private static System.Text.Json.Nodes.JsonObject NewRegressionTest()
            => ContractCompilerTests.Criterion(
                "negative-add-regression-test",
                "the new regression test for negative Add passes",
                ContractCompilerTests.ExitCodeCheck("dotnet test --filter NegativeAdd", 0));

        // Records the first model prompt, then stops the run.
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
