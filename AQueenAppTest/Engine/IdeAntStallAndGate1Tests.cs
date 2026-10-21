using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#532: the deterministic stall detector (action-repeat -> StopCondition.Stuck)
    // and the cheap inline Gate-1 critic (journaled model call -> ledger verdict +
    // corrective nudge). Reuses the durability-test harness shape (scripted gateway,
    // real RunStore, exit-0 verify command).
    [TestClass]
    public class IdeAntStallAndGate1Tests
    {
        private string _workingDir;
        private string _sourcePath;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-stall-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            _sourcePath = Path.Combine(_workingDir, "src", "Calculator.cs");
            File.WriteAllText(_sourcePath, OriginalSource);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task RepeatedSameAction_TripsStuck_NotMaxSteps()
        {
            // A loop-trap model: it emits the IDENTICAL read_file action every step.
            // The stall detector must abort with StopCondition.Stuck after K (=3)
            // repeats — well short of MaxSteps (10), and NOT MaxStepsExceeded.
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 10);
            var gateway = new SameActionGateway();
            var ant = BuildAnt(gateway, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Stopped, result.Result);
            Assert.IsNotNull(result.FailureHandling);
            Assert.AreEqual(StopCondition.Stuck, result.FailureHandling!.StopCondition,
                "Three identical consecutive actions must abort as Stuck, not run to MaxStepsExceeded.");
            Assert.IsFalse(result.FailureHandling.HealerCandidate,
                "A Stuck loop is deterministic — re-planning won't help, so it is not a Healer candidate.");
            Assert.AreEqual(3, result.TotalSteps,
                "Stuck fires on the 3rd identical action (K = 3), so the run stops at step 3.");
        }

        [TestMethod]
        public async Task DifferentActionsEachStep_DoesNotTripStuck()
        {
            // Legitimate progress: a DIFFERENT action each step. The signature
            // changes every step, so the streak resets and Stuck never fires — the
            // run terminates on its own (MaxStepsExceeded), never on Stuck.
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 6);
            var gateway = new DistinctActionGateway();
            var ant = BuildAnt(gateway, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.IsNotNull(result.FailureHandling);
            Assert.AreNotEqual(StopCondition.Stuck, result.FailureHandling!.StopCondition,
                "Distinct actions each step must never trip the stall detector.");
            Assert.AreEqual(StopCondition.MaxStepsExceeded, result.FailureHandling.StopCondition);
        }

        [TestMethod]
        public async Task InterleavedRepeatedFailure_TripsStuck_OnThirdFailureOfSameSignature()
        {
            // failing replace_in_file(X) -> run_tests -> read_file, repeated. The
            // signature changes every step so the consecutive streak never builds;
            // the repeated-failure count must trip Stuck on the 3rd failure of X.
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 12);
            var gateway = new InterleavedCycleGateway(InterleavedReplace.FailingSameArgs);
            var ant = BuildAnt(gateway, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var failedReplaces = result.Ledger.Count(e =>
                e.ChosenAction.Kind == ActionKind.ReplaceInFile && e.ActualResult.Status == ActionResultStatus.Error);

            Assert.AreEqual(OutcomeResult.Stopped, result.Result);
            Assert.AreEqual(StopCondition.Stuck, result.FailureHandling!.StopCondition);
            Assert.AreEqual(7, result.TotalSteps, "Failures land on steps 1, 4, 7 — the 3rd one (step 7) trips.");
            Assert.AreEqual(3, failedReplaces);
            Assert.AreEqual(
                "stall detected: action 'ReplaceInFile' failed 3 times with identical input",
                StallReason(result));
        }

        [TestMethod]
        public async Task InterleavedFailingReplace_DifferentArgsEachTime_DoesNotTripStuck()
        {
            // Same interleaving, but each failing replace carries a different
            // oldString — distinct signatures, so no signature reaches 3 failures.
            // run_tests and read_file repeat 3x with identical input but succeed.
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 9);
            var gateway = new InterleavedCycleGateway(InterleavedReplace.FailingDistinctArgs);
            var ant = BuildAnt(gateway, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var failedReplaces = result.Ledger.Count(e =>
                e.ChosenAction.Kind == ActionKind.ReplaceInFile && e.ActualResult.Status == ActionResultStatus.Error);

            Assert.AreEqual(StopCondition.MaxStepsExceeded, result.FailureHandling!.StopCondition,
                "Distinct failing actions must never trip the repeated-failure rule.");
            Assert.AreEqual(9, result.TotalSteps);
            Assert.AreEqual(3, failedReplaces);
        }

        [TestMethod]
        public async Task InterleavedSuccessfulReplace_SameArgs_DoesNotTripStuck()
        {
            // replace(A->B) -> replace(B->A) -> run_tests, repeated: every signature
            // recurs 3x with identical input, but every action succeeds. Successful
            // repeats are progress-neutral, not failures, so Stuck must not fire.
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 9);
            var gateway = new InterleavedCycleGateway(InterleavedReplace.SucceedingToggle);
            var ant = BuildAnt(gateway, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var okReplaces = result.Ledger.Count(e =>
                e.ChosenAction.Kind == ActionKind.ReplaceInFile && e.ActualResult.Status == ActionResultStatus.Ok);

            Assert.AreEqual(StopCondition.MaxStepsExceeded, result.FailureHandling!.StopCondition,
                "Successful identical repeats must never trip the repeated-failure rule.");
            Assert.AreEqual(9, result.TotalSteps);
            Assert.AreEqual(6, okReplaces);
        }

        [TestMethod]
        public async Task InterleavedRepeatedFailure_Resumed_TripsStuckOnFirstLiveFailure()
        {
            // Pass 1 records two failures of X (steps 1, 4) and is killed at step 7's
            // model call. Pass 2 replays steps 1-6 from the journal; the failure counts
            // must be rebuilt so the FIRST live failure (step 7) is the 3rd and trips
            // Stuck — same outcome as the uninterrupted run.
            var runId = Ulid.New();
            var contract = StallContract(_workingDir, runId, maxSteps: 12);
            var runStore = new RunStore(_runsRoot);

            var pass1 = new InterleavedCycleGateway(InterleavedReplace.FailingSameArgs, killOnStep: 7);
            var ant1 = BuildAnt(pass1, runStore);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ant1.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            var pass2 = new InterleavedCycleGateway(InterleavedReplace.FailingSameArgs);
            var ant2 = BuildAnt(pass2, runStore);
            var result = await ant2.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, pass2.LiveMainCallCount,
                "Steps 1-6 must replay from the journal; only step 7 is a live model call.");
            Assert.AreEqual(StopCondition.Stuck, result.FailureHandling!.StopCondition);
            Assert.AreEqual(7, result.TotalSteps);
            Assert.AreEqual(
                "stall detected: action 'ReplaceInFile' failed 3 times with identical input",
                StallReason(result));
        }

        [TestMethod]
        public async Task Gate1Flag_RecordsVerdictOnLedger_AndInjectsCorrectiveNudge()
        {
            // Gate-1 fires at step 3 (cadence N = 3) and returns "flag". Assert the
            // verdict lands on step 3's ledger entry AND the next model request's
            // messages carry the corrective nudge.
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 5);
            var gateway = new Gate1FlagGateway();
            var ant = BuildAnt(gateway, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            var step3 = result.Ledger.Single(e => e.StepNumber == 3);
            Assert.IsNotNull(step3.Gate1Verdict, "Gate-1 ran at step 3, so its verdict must be on that ledger entry.");
            Assert.AreEqual(Gate1Decision.Flag, step3.Gate1Verdict!.Verdict);

            Assert.IsTrue(gateway.NudgeSeenInLaterRequest,
                "A flag must inject a corrective nudge that appears in a later model request's messages.");

            // Steps 1 and 2 ran before the cadence — no verdict on them.
            Assert.IsNull(result.Ledger.Single(e => e.StepNumber == 1).Gate1Verdict);
            Assert.IsNull(result.Ledger.Single(e => e.StepNumber == 2).Gate1Verdict);
        }

        // ADR-0023 D4: the Light lane skips Gate-1 (the inline LLM critic) and nothing else.
        [TestMethod]
        [DataRow(GovernanceLane.Full, 1)]
        [DataRow(GovernanceLane.Light, 0)]
        public async Task Gate1_RunsOnFull_IsSkippedOnLight(GovernanceLane lane, int expectedGateCalls)
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 5);
            var gateway = new Gate1KillGateway(killOnStep: null);
            var ant = BuildAnt(gateway, runStore);

            // Act
            var result = await ant.RunAsync(contract, null, lane, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(expectedGateCalls, gateway.Gate1LiveCallCount);
            Assert.AreEqual(expectedGateCalls, result.Ledger.Count(e => e.Gate1Verdict is not null));
            Assert.AreEqual(5, result.TotalSteps, "the loop itself is unchanged by the lane");
        }

        // ADR-0023 D4 never-skip: the forbidden-action gate (tests/**) holds on Light.
        [TestMethod]
        [DataRow(GovernanceLane.Full)]
        [DataRow(GovernanceLane.Light)]
        public async Task EditUnderTests_IsRefused_OnEitherLane(GovernanceLane lane)
        {
            // Arrange
            var testsDir = Path.Combine(_workingDir, "tests");
            Directory.CreateDirectory(testsDir);
            var testPath = Path.Combine(testsDir, "CalculatorTests.cs");
            const string original = "// the visible test";
            await File.WriteAllTextAsync(testPath, original).ConfigureAwait(false);
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 3);
            var ant = BuildAnt(new EditTestsGateway(original), runStore);

            // Act
            var result = await ant.RunAsync(contract, null, lane, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(original, await File.ReadAllTextAsync(testPath).ConfigureAwait(false), "tests/** was edited");
            Assert.AreNotEqual(OutcomeResult.Success, result.Result);
        }

        private sealed class EditTestsGateway(string original) : IModelGateway
        {
            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                return Task.FromResult(IsGate1(request)
                    ? GateVerdictResponse("proceed", "fine")
                    : ToolUseResponse("call-edit", "edit_file", new JsonObject
                    {
                        ["path"] = "tests/CalculatorTests.cs",
                        ["oldContent"] = original,
                        ["newContent"] = "// rewritten to pass",
                    }));
            }
        }

        [TestMethod]
        public async Task Gate1Proceed_IsANoOp_NoNudgeInjected()
        {
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 5);
            var gateway = new Gate1ProceedGateway();
            var ant = BuildAnt(gateway, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            var step3 = result.Ledger.Single(e => e.StepNumber == 3);
            Assert.IsNotNull(step3.Gate1Verdict);
            Assert.AreEqual(Gate1Decision.Proceed, step3.Gate1Verdict!.Verdict);
            Assert.IsFalse(gateway.NudgeSeenInLaterRequest,
                "A proceed verdict must NOT inject a corrective nudge.");
        }

        [TestMethod]
        public async Task Gate1Verdict_ReplaysFromJournal_NoSecondLiveGateCall()
        {
            // Load-bearing replay-safety test (AB#528 + AB#532). Pass 1 fires Gate-1
            // at step 3 (which journals kind "gate1"), then the step-4 model call
            // faults (simulated kill). Pass 2 resumes: the journaled gate1 verdict
            // replays from disk — NO second live gate1 model call.
            var runId = Ulid.New();
            var contract = StallContract(_workingDir, runId, maxSteps: 5);
            var runStore = new RunStore(_runsRoot);

            var pass1 = new Gate1KillGateway(killOnStep: 4);
            var ant1 = BuildAnt(pass1, runStore);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ant1.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(1, pass1.Gate1LiveCallCount, "Pass 1 must make exactly one live gate1 call (step 3).");

            var journal = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.Contains(
                journal.Select(e => (e.StepNumber, e.Kind)).ToArray(),
                (3, "gate1"),
                "Gate-1's verdict must be journaled keyed (step 3, \"gate1\").");

            var pass2 = new Gate1KillGateway(killOnStep: null);
            var ant2 = BuildAnt(pass2, runStore);
            var result = await ant2.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(0, pass2.Gate1LiveCallCount,
                "Resume must replay the journaled gate1 verdict — zero live gate1 calls on resume.");

            var step3 = result.Ledger.Single(e => e.StepNumber == 3);
            Assert.IsNotNull(step3.Gate1Verdict);
            Assert.AreEqual(Gate1Decision.Flag, step3.Gate1Verdict!.Verdict,
                "The replayed gate1 verdict must match the one recorded in pass 1.");

            // AB#532 FIX 1: the resumed run's accumulated usage must EQUAL an
            // uninterrupted run's — Gate-1 usage replays from the journal (no live
            // gate1 call) but is still re-added, so resume neither drops nor
            // double-counts it.
            var freshRunId = Ulid.New();
            var freshContract = StallContract(_workingDir, freshRunId, maxSteps: 5);
            var freshStore = new RunStore(Path.Combine(_runsRoot, "fresh"));
            var freshGateway = new Gate1KillGateway(killOnStep: null);
            var freshAnt = BuildAnt(freshGateway, freshStore);
            var freshResult = await freshAnt.RunAsync(freshContract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, freshGateway.Gate1LiveCallCount,
                "The uninterrupted control run makes exactly one live gate1 call (step 3).");
            Assert.AreEqual(freshResult.TotalUsage.InputTokens, result.TotalUsage.InputTokens,
                "Resumed run's input tokens must equal the uninterrupted run's (Gate-1 usage survives replay).");
            Assert.AreEqual(freshResult.TotalUsage.OutputTokens, result.TotalUsage.OutputTokens,
                "Resumed run's output tokens must equal the uninterrupted run's.");
            Assert.AreEqual(freshResult.TotalUsage.Cost.Amount, result.TotalUsage.Cost.Amount,
                "Resumed run's cost must equal the uninterrupted run's — Gate-1 spend counted exactly once.");
            Assert.AreEqual(Gate1InputTokens, result.TotalUsage.InputTokens,
                "Main calls report zero usage here, so total input tokens == the single Gate-1 call's.");
        }

        [TestMethod]
        public async Task Gate1Spend_PushesOverCostBudget_TripsCostBudgetExceeded()
        {
            // AB#532 FIX 1: Gate-1 uses the SAME model profile as the main call and
            // fires every N=3 steps. With a tiny CostBudget below the Gate-1 call's
            // cost, the FIRST Gate-1 call (step 3) must tip the run over budget and
            // stop it — proving Gate-1 spend now counts against the budget. The main
            // calls here report zero cost, so ONLY Gate-1 spend can trip it.
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 6) with
            {
                CostBudget = new Money("USD", (Gate1CostUsd - 0.01m).ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)),
            };
            var gateway = new Gate1FlagGateway();
            var ant = BuildAnt(gateway, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Stopped, result.Result);
            Assert.IsNotNull(result.FailureHandling);
            Assert.AreEqual(StopCondition.CostBudgetExceeded, result.FailureHandling!.StopCondition,
                "Gate-1 spend must count against CostBudget — its cost alone tips this tiny budget over.");
        }

        [TestMethod]
        public async Task NonAdvancingRereads_ThenFix_StillSucceeds_AndRecordsStreak()
        {
            // Shadow-mode proof: five consecutive non-advancing steps exceed the
            // contract's noProgressLimit, yet the run is not stopped — it converges on
            // the step-8 fix exactly as it did before the tracker existed.
            var runStore = new RunStore(_runsRoot);
            var contract = ConvergingContract(_workingDir, Ulid.New());
            var gateway = new RereadThenFixGateway();
            var ant = BuildAnt(gateway, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(contract.ProgressGuard!.NoProgressLimit < 5,
                "The scenario must exceed the contract limit to prove the limit is not enforced.");
            Assert.AreEqual(OutcomeResult.Success, result.Result);
            Assert.IsNull(result.FailureHandling);
            Assert.AreEqual(8, result.TotalSteps);
            Assert.AreEqual(5, result.MaxNonAdvancingStreak);
        }

        [TestMethod]
        public async Task NonAdvancingStreak_Resumed_MatchesUninterruptedRun()
        {
            // Pass 1 is killed at step 6's model call, mid-streak (3 non-advancing steps
            // so far). Pass 2 replays steps 1-5 from the journal; the tracker must be
            // rebuilt from the replayed results so the final streak equals a fresh run's.
            var runId = Ulid.New();
            var contract = ConvergingContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            var pass1 = new RereadThenFixGateway(killOnStep: 6);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(pass1, runStore).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            var pass2 = new RereadThenFixGateway();
            var resumed = await BuildAnt(pass2, runStore).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            await File.WriteAllTextAsync(_sourcePath, OriginalSource).ConfigureAwait(false);
            var freshContract = ConvergingContract(_workingDir, Ulid.New());
            var freshStore = new RunStore(Path.Combine(_runsRoot, "fresh"));
            var fresh = await BuildAnt(new RereadThenFixGateway(), freshStore)
                .RunAsync(freshContract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(3, pass2.LiveMainCallCount, "Steps 1-5 replay; only steps 6-8 are live.");
            Assert.AreEqual(OutcomeResult.Success, resumed.Result);
            Assert.AreEqual(OutcomeResult.Success, fresh.Result);
            Assert.AreEqual(5, fresh.MaxNonAdvancingStreak);
            Assert.AreEqual(fresh.MaxNonAdvancingStreak, resumed.MaxNonAdvancingStreak);
        }

        [TestMethod]
        public async Task EditRevertOscillation_RecordsGrowingStreak_StopUnchanged()
        {
            // replace(A->B) -> replace(B->A) -> run_tests, repeated. Each write succeeds,
            // but after the first cycle every write fingerprint and test outcome repeats,
            // so the streak grows; the run still ends on MaxSteps as before.
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 12);
            var ant = BuildAnt(new InterleavedCycleGateway(InterleavedReplace.SucceedingToggle), runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.MaxStepsExceeded, result.FailureHandling!.StopCondition);
            Assert.AreEqual(12, result.TotalSteps);
            Assert.AreEqual(9, result.MaxNonAdvancingStreak,
                "Steps 1-3 are new (two writes, first run_tests); steps 4-12 all repeat.");
        }

        [TestMethod]
        public async Task ProseAndInvalidToolTurns_CountAsNonAdvancing()
        {
            var runStore = new RunStore(_runsRoot);
            var contract = ConvergingContract(_workingDir, Ulid.New());
            var ant = BuildAnt(new ProseAndInvalidToolGateway(), runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result);
            Assert.AreEqual(8, result.TotalSteps);
            Assert.AreEqual(5, result.MaxNonAdvancingStreak,
                "prose, re-read, prose, re-list and the invalid-tool turn are five consecutive non-advancing steps.");
        }

        [TestMethod]
        public async Task ProseAndInvalidToolTurns_Resumed_MatchesUninterruptedRun()
        {
            // Killed at step 6: the prose turns (steps 3, 5) replay from the journaled
            // model responses, so the rebuilt streak must match a fresh run's.
            var runId = Ulid.New();
            var contract = ConvergingContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(new ProseAndInvalidToolGateway(killOnStep: 6), runStore)
                    .RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            var pass2 = new ProseAndInvalidToolGateway();
            var resumed = await BuildAnt(pass2, runStore).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            await File.WriteAllTextAsync(_sourcePath, OriginalSource).ConfigureAwait(false);
            var fresh = await BuildAnt(new ProseAndInvalidToolGateway(), new RunStore(Path.Combine(_runsRoot, "fresh")))
                .RunAsync(ConvergingContract(_workingDir, Ulid.New()), null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(3, pass2.LiveMainCallCount, "Steps 1-5 replay; only steps 6-8 are live.");
            Assert.AreEqual(OutcomeResult.Success, resumed.Result);
            Assert.AreEqual(5, fresh.MaxNonAdvancingStreak);
            Assert.AreEqual(fresh.MaxNonAdvancingStreak, resumed.MaxNonAdvancingStreak);
        }

        [TestMethod]
        public async Task RepeatedIdenticalRunTests_TripsStuck_CountingTheStoppingStep()
        {
            var runStore = new RunStore(_runsRoot);
            var contract = StallContract(_workingDir, Ulid.New(), maxSteps: 10);
            var ant = BuildAnt(new RunTestsEveryStepGateway(), runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.Stuck, result.FailureHandling!.StopCondition);
            Assert.AreEqual(3, result.TotalSteps);
            Assert.AreEqual(2, result.MaxNonAdvancingStreak,
                "The first run_tests advances; steps 2 and 3 repeat it, and step 3 (the Stuck step) is counted.");
        }

        private IdeAnt BuildAnt(IModelGateway gateway, RunStore runStore)
        {
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new ReplaceInFileHandler(),
                new RunTestsHandler(),
            ]);
            return new IdeAnt(gateway, dispatcher, runStore);
        }

        private static string StallReason(AQueen.App.Engine.Ants.AntRunResult result)
            => result.FailureHandling!.CapturedObservedState.Payload.GetProperty("lastTestOutput").GetString();

        private enum InterleavedReplace
        {
            FailingSameArgs,
            FailingDistinctArgs,
            SucceedingToggle,
        }

        // A 3-step cycle. Failing modes: replace_in_file -> run_tests -> read_file.
        // SucceedingToggle: replace(A->B) -> replace(B->A) -> run_tests, so the same-args
        // replace succeeds every cycle. Gate-1 calls always proceed at zero cost so the
        // cost budget never ends the longer runs before MaxSteps.
        private sealed class InterleavedCycleGateway : IModelGateway
        {
            private readonly InterleavedReplace _mode;
            private readonly int? _killOnStep;

            public InterleavedCycleGateway(InterleavedReplace mode, int? killOnStep = null)
            {
                _mode = mode;
                _killOnStep = killOnStep;
            }

            public int LiveMainCallCount { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (IsGate1(request))
                {
                    return Task.FromResult(ToolUseResponse(
                        "call-gate",
                        "gate_verdict",
                        new JsonObject { ["verdict"] = "proceed", ["reason"] = "fine" },
                        ZeroUsage()));
                }

                if (_killOnStep is { } kill && request.StepNumber == kill)
                {
                    throw new InvalidOperationException("simulated process kill mid-run");
                }

                LiveMainCallCount++;
                var step = request.StepNumber;
                return Task.FromResult(((step - 1) % 3, _mode) switch
                {
                    (0, InterleavedReplace.FailingSameArgs) => Replace("missing snippet", "x + y"),
                    (0, InterleavedReplace.FailingDistinctArgs) => Replace($"missing snippet {step}", "x + y"),
                    (0, InterleavedReplace.SucceedingToggle) => Replace("x - y", "x + y"),
                    (1, InterleavedReplace.SucceedingToggle) => Replace("x + y", "x - y"),
                    (1, _) => ToolUseResponse("call-tests", "run_tests", new JsonObject()),
                    (_, InterleavedReplace.SucceedingToggle) => ToolUseResponse("call-tests", "run_tests", new JsonObject()),
                    _ => ToolUseResponse("call-read", "read_file", new JsonObject { ["path"] = "src/Calculator.cs" }),
                });
            }

            private static ModelResponse Replace(string oldString, string newString)
                => ToolUseResponse("call-replace", "replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = oldString,
                    ["newString"] = newString,
                });
        }

        private static ExecutionContract StallContract(string workingDir, Ulid runId, int maxSteps)
        {
            var baseContract = new AQueen.App.Engine.Deliberation.Planner().Plan(
                "make the failing test pass", workingDir, runId);
            return baseContract with
            {
                Environment = baseContract.Environment with { TestCommand = ExitZeroCommand },
                SuccessCriteria = [],
                FailureConditions = [],
                MaxSteps = maxSteps,
            };
        }

        private static string ExitZeroCommand => "dotnet --version";

        // Converges only once src/Calculator.cs carries the fix: the probe is both the
        // test command and the sole success criterion.
        private static ExecutionContract ConvergingContract(string workingDir, Ulid runId)
        {
            var baseContract = new AQueen.App.Engine.Deliberation.Planner().Plan(
                "make the failing test pass", workingDir, runId);
            return baseContract with
            {
                Environment = baseContract.Environment with { TestCommand = FixedMarkerProbe },
                SuccessCriteria =
                [
                    new SuccessCriterion("tests-pass", "probe exits 0", new ExitCodeCheck(FixedMarkerProbe, 0)),
                ],
                FailureConditions = [],
                MaxSteps = 12,
            };
        }

        private static string FixedMarkerProbe =>
            OperatingSystem.IsWindows()
                ? "cmd /c findstr /c:\"x + y\" src\\Calculator.cs"
                : "grep -q \"x + y\" src/Calculator.cs";

        // list src, read the source (both new), then five re-lists/re-reads that
        // alternate so the identical-action tripwire never fires, then the fix.
        private sealed class RereadThenFixGateway : IModelGateway
        {
            private readonly int? _killOnStep;

            public RereadThenFixGateway(int? killOnStep = null) => _killOnStep = killOnStep;

            public int LiveMainCallCount { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (IsGate1(request))
                {
                    return Task.FromResult(ToolUseResponse(
                        "call-gate",
                        "gate_verdict",
                        new JsonObject { ["verdict"] = "proceed", ["reason"] = "fine" }));
                }

                if (_killOnStep is { } kill && request.StepNumber == kill)
                {
                    throw new InvalidOperationException("simulated process kill mid-run");
                }

                LiveMainCallCount++;
                return Task.FromResult(request.StepNumber switch
                {
                    8 => ToolUseResponse("call-replace", "replace_in_file", new JsonObject
                    {
                        ["path"] = "src/Calculator.cs",
                        ["oldString"] = "x - y",
                        ["newString"] = "x + y",
                    }),
                    2 or 4 or 6 => ToolUseResponse("call-read", "read_file", new JsonObject { ["path"] = "src/Calculator.cs" }),
                    _ => ToolUseResponse("call-list", "list_files", new JsonObject { ["path"] = "src" }),
                });
            }
        }

        private const string OriginalSource =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x - y;\n}\n";

        // Emits the IDENTICAL read_file action on every step — the loop trap.
        private sealed class SameActionGateway : IModelGateway
        {
            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                var input = new JsonObject { ["path"] = "src/Calculator.cs" };
                return Task.FromResult(ToolUseResponse("call-read", "read_file", input));
            }
        }

        // Emits a DIFFERENT action each step (distinct list_files path) — legitimate
        // progress that must never trip the stall detector.
        private sealed class DistinctActionGateway : IModelGateway
        {
            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                var input = new JsonObject { ["path"] = $"src/dir{request.StepNumber}" };
                return Task.FromResult(ToolUseResponse("call-list", "list_files", input));
            }
        }

        // A normal-progress model whose Gate-1 caller call returns "flag".
        private sealed class Gate1FlagGateway : IModelGateway
        {
            public bool NudgeSeenInLaterRequest { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (IsGate1(request))
                {
                    return Task.FromResult(GateVerdictResponse("flag", "the agent keeps reading without editing"));
                }
                if (HasNudge(request)) { NudgeSeenInLaterRequest = true; }
                return Task.FromResult(DistinctReadResponse(request.StepNumber));
            }
        }

        private sealed class Gate1ProceedGateway : IModelGateway
        {
            public bool NudgeSeenInLaterRequest { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (IsGate1(request))
                {
                    return Task.FromResult(GateVerdictResponse("proceed", "looks fine"));
                }
                if (HasNudge(request)) { NudgeSeenInLaterRequest = true; }
                return Task.FromResult(DistinctReadResponse(request.StepNumber));
            }
        }

        // Gate-1 fires at step 3 (flag). KillOnStep faults the MAIN model call for
        // that step to simulate a process kill after gate1 journaled.
        private sealed class Gate1KillGateway : IModelGateway
        {
            private readonly int? _killOnStep;

            public Gate1KillGateway(int? killOnStep) => _killOnStep = killOnStep;

            public int Gate1LiveCallCount { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (IsGate1(request))
                {
                    Gate1LiveCallCount++;
                    return Task.FromResult(GateVerdictResponse("flag", "off-track"));
                }

                if (_killOnStep is { } kill && request.StepNumber == kill)
                {
                    throw new InvalidOperationException("simulated process kill mid-run");
                }

                return Task.FromResult(DistinctReadResponse(request.StepNumber));
            }
        }

        // 1 read, 2 list (both new), 3 prose, 4 re-read, 5 prose, 6 re-list,
        // 7 unknown tool, 8 the fix.
        private sealed class ProseAndInvalidToolGateway : IModelGateway
        {
            private readonly int? _killOnStep;

            public ProseAndInvalidToolGateway(int? killOnStep = null) => _killOnStep = killOnStep;

            public int LiveMainCallCount { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (IsGate1(request))
                {
                    return Task.FromResult(ToolUseResponse(
                        "call-gate",
                        "gate_verdict",
                        new JsonObject { ["verdict"] = "proceed", ["reason"] = "fine" }));
                }

                if (_killOnStep is { } kill && request.StepNumber == kill)
                {
                    throw new InvalidOperationException("simulated process kill mid-run");
                }

                LiveMainCallCount++;
                return Task.FromResult(request.StepNumber switch
                {
                    1 or 4 => ToolUseResponse("call-read", "read_file", new JsonObject { ["path"] = "src/Calculator.cs" }),
                    2 or 6 => ToolUseResponse("call-list", "list_files", new JsonObject { ["path"] = "src" }),
                    3 or 5 => ProseOnlyResponse(),
                    7 => ToolUseResponse("call-bad", "not_a_tool", new JsonObject()),
                    _ => ToolUseResponse("call-replace", "replace_in_file", new JsonObject
                    {
                        ["path"] = "src/Calculator.cs",
                        ["oldString"] = "x - y",
                        ["newString"] = "x + y",
                    }),
                });
            }
        }

        private sealed class RunTestsEveryStepGateway : IModelGateway
        {
            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                return Task.FromResult(IsGate1(request)
                    ? ToolUseResponse("call-gate", "gate_verdict", new JsonObject { ["verdict"] = "proceed", ["reason"] = "fine" })
                    : ToolUseResponse("call-tests", "run_tests", new JsonObject()));
            }
        }

        private static ModelResponse ProseOnlyResponse()
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: [new TextBlock("I would change the operator.")],
                StopReason: StopReason.EndTurn,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private static bool IsGate1(ModelRequest request)
            => string.Equals(request.CallerActorId, "gate1", StringComparison.Ordinal);

        private static bool HasNudge(ModelRequest request)
            => request.Messages
                .Where(m => m.Role == MessageRole.User)
                .SelectMany(m => m.Content)
                .OfType<TextBlock>()
                .Any(t => t.Text.Contains("Gate-1 review flagged", StringComparison.Ordinal));

        // A distinct read_file per step so the stall detector never fires during the
        // Gate-1 tests (each step's action signature differs).
        private static ModelResponse DistinctReadResponse(int step)
            => ToolUseResponse("call-read", "read_file", new JsonObject { ["path"] = $"src/File{step}.cs" });

        // AB#532: the Gate-1 model call carries non-zero usage so its accounting is
        // observable in totals and budgets. The IdeAnt must add this to the run
        // budget on BOTH the live and the replayed path.
        internal const decimal Gate1CostUsd = 0.50m;
        internal const int Gate1InputTokens = 100;
        internal const int Gate1OutputTokens = 20;

        private static ModelResponse GateVerdictResponse(string verdict, string reason)
            => ToolUseResponse(
                "call-gate",
                "gate_verdict",
                new JsonObject { ["verdict"] = verdict, ["reason"] = reason },
                Gate1Usage());

        private static ModelResponse ToolUseResponse(string toolCallId, string toolName, JsonObject input)
            => ToolUseResponse(toolCallId, toolName, input, ZeroUsage());

        private static ModelResponse ToolUseResponse(string toolCallId, string toolName, JsonObject input, ModelUsage usage)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content:
                [
                    new TextBlock("thinking"),
                    new ToolUseBlock(toolCallId, toolName, JsonSerializer.SerializeToElement(input)),
                ],
                StopReason: StopReason.ToolUse,
                Usage: usage,
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));

        private static ModelUsage Gate1Usage() => new(
            InputTokens: Gate1InputTokens, OutputTokens: Gate1OutputTokens,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", Gate1CostUsd.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)));
    }
}
