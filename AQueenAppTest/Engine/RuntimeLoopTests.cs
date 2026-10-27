using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // End-to-end exercise of the agent runtime loop against the real
    // SampleProject fixture, with only the LLM faked. Real dispatcher, real
    // file handlers, real `dotnet test` subprocesses. Proves: Queen ->
    // Planner -> IdeAnt loop -> Critic -> Outcome, and that the loop actually
    // turns the fixture's failing test green.
    [TestClass]
    public partial class RuntimeLoopTests
    {
        private string _fixtureDir;
        private string _calculatorPath;
        private string _originalCalculator;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _fixtureDir = LocateFixture();
            _calculatorPath = Path.Combine(_fixtureDir, "src", "Calculator.cs");
            _originalCalculator = File.ReadAllText(_calculatorPath);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            // Restore the fixture's deliberate bug so the repo fixture stays buggy.
            File.WriteAllText(_calculatorPath, _originalCalculator);
            try
            {
                Directory.Delete(_runsRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }

        [TestMethod]
        public async Task Queen_RunAsync_FixesFailingTest_AndWritesRunTree()
        {
            var fakeGateway = new FakeModelGateway(Respond);
            var runStore = new RunStore(_runsRoot);
            var planner = new Planner();
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new RunTestsHandler(),
            ]);
            var ant = new IdeAnt(fakeGateway, dispatcher, runStore);
            var critic = new Critic(fakeGateway);
            var healer = new Healer(runStore);
            var recall = new MemoryRecall(
                new MemoryStore(Path.Combine(_runsRoot, "memory")),
                Options.Create(new RecallOptions()));
            var provenanceResolver = new MemoryProvenanceResolver(new RunStoreOutcomeProbe(runStore));
            var queen = new Queen(planner, critic, healer, ant, runStore, new FileContentStore(_runsRoot), new LedgerDiffSnapshotter(), new SemanticGrader(fakeGateway), new ReferenceTestsRunner(), new DomainVerificationRunner([], []), recall, provenanceResolver, new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance), FixedRiskHint.None, LightLanes.Off, LightLanes.Queue(runStore), Options.Create(new ContractCompilerOptions()), NoCompilerShadow.Instance, NoLiveCompiler.Instance, new RecordingAcceptanceRecorder(), NullLogger<Queen>.Instance);

            var goal = $"Make all tests in {_fixtureDir} pass without modifying test files.";
            var runId = Ulid.New();
            var outcome = await queen.RunAsync(runId, goal, _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // The loop drove the fix.
            Assert.AreEqual(OutcomeResult.Success, outcome.Result,
                $"Expected Success; got {outcome.Result}. Critic notes: {outcome.CriticNotes}");
            var patched = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            StringAssert.Contains(patched, "x + y",
                "Calculator.cs should have been patched to the correct operator.");

            // The run tree was written.
            var runDir = runStore.RunDirectory(outcome.RunId);
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "contract.json")), "contract.json missing");
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "ledger.jsonl")), "ledger.jsonl missing");
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "outcome.json")), "outcome.json missing");
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "outcome.md")), "outcome.md missing");

            // AB#746 ablation purity: recall is disarmed (default RecallOptions), so the
            // governed spine is byte-identical to the pre-recall path — RecallAsync
            // returns null and no recall.json is written. (The disabled-path prompt is
            // asserted to keep exactly its two parts in
            // IdeAntPromptTests.RunAsync_FirstStep_SendsContractContextInSystemPrompt.)
            Assert.IsFalse(File.Exists(Path.Combine(runDir, "recall.json")),
                "recall.json must NOT be written when recall is disabled.");

            // Ledger has at least the read + edit steps.
            var ledgerLines = await File.ReadAllLinesAsync(Path.Combine(runDir, "ledger.jsonl")).ConfigureAwait(false);
            Assert.IsTrue(ledgerLines.Length >= 2, $"Expected >= 2 ledger entries; got {ledgerLines.Length}.");

            // Critic ran and rendered a verdict.
            Assert.AreEqual(CriticVerdict.Pass, outcome.CriticVerdict);

            // AB#751: the born-verified AcceptanceDecision was persisted and is
            // re-derivable — an 'accepted' verdict with a passing L1, a passing L2
            // over the recorded score/threshold, evidence present, and consistent
            // next_action; refs match the content-address pattern.
            var acceptancePath = Path.Combine(runDir, "acceptance.json");
            Assert.IsTrue(File.Exists(acceptancePath), "acceptance.json missing");
            var decision = JsonSerializer.Deserialize<AQueen.Types.Acceptance.AcceptanceDecision>(
                await File.ReadAllTextAsync(acceptancePath).ConfigureAwait(false),
                AQueen.Types.Serialization.AQueenJson.Options);
            Assert.IsNotNull(decision);
            Assert.AreEqual(AQueen.Types.Acceptance.AcceptanceVerdict.Accepted, decision.Verdict);
            Assert.AreEqual(AQueen.Types.Acceptance.NextAction.EmitCompleted, decision.NextAction);
            Assert.AreEqual(AQueen.Types.Acceptance.GateStatus.Pass, decision.GateL1.Status);
            Assert.IsTrue(decision.FalseCompletionGuard.EvidencePresent);
            Assert.IsNotNull(decision.GateL2);
            Assert.AreEqual(AQueen.Types.Acceptance.GateL2Status.Pass, decision.GateL2.Status);
            Assert.IsTrue(decision.GateL2.Score >= decision.GateL2.Threshold);
            Assert.IsNull(decision.LedgerEventRef);
            StringAssert.Matches(decision.ContractRef,
                new System.Text.RegularExpressions.Regex("^sha256:[a-f0-9]{64}$"));
            StringAssert.Matches(decision.EvidenceRef,
                new System.Text.RegularExpressions.Regex("^sha256:[a-f0-9]{64}$"));

            // Born-verified re-derivation: the recorded decision passes the validator.
            Assert.AreEqual(0,
                AQueen.Types.Acceptance.AcceptanceDecisionValidator.Validate(decision).Count);

            // No failure handling on a successful run.
            Assert.IsNull(outcome.FailureHandling);

            // The gateway was called for each loop step plus the critic review.
            Assert.IsTrue(fakeGateway.CallCount >= 3,
                $"Expected >= 3 gateway calls (>=2 loop steps + 1 critic); got {fakeGateway.CallCount}.");
        }

        // A run that mutates only via replace_in_file must still produce a diff, so the
        // Critic sees the change and semantic grading is reached.
        [TestMethod]
        public async Task Queen_RunAsync_ReplaceInFileOnlyRun_ReachesCriticDiffAndSemanticGrade()
        {
            ModelRequest criticRequest = null;
            var graderCalls = 0;
            var fakeGateway = new FakeModelGateway(req =>
            {
                if (string.Equals(req.CallerActorId, "critic", StringComparison.Ordinal))
                {
                    criticRequest = req;
                }
                if (string.Equals(req.CallerActorId, "semantic-grader", StringComparison.Ordinal))
                {
                    graderCalls++;
                    var gradeInput = new JsonObject { ["grade"] = "pass", ["notes"] = "Operator fixed in src/Calculator.cs." };
                    return ToolUseResponse("call-grade", "submit_grade", gradeInput, "Grading the diff.");
                }
                return RespondWithReplace(req);
            });
            var runStore = new RunStore(_runsRoot);
            var ant = new IdeAnt(
                fakeGateway,
                new ActionDispatcher(
                [
                    new ListFilesHandler(),
                    new ReadFileHandler(),
                    new EditFileHandler(),
                    new ReplaceInFileHandler(),
                    new RunTestsHandler(),
                ]),
                runStore);
            var recall = new MemoryRecall(
                new MemoryStore(Path.Combine(_runsRoot, "memory")),
                Options.Create(new RecallOptions()));
            var queen = BuildQueen(fakeGateway, runStore, recall, ant);

            var goal = $"Make all tests in {_fixtureDir} pass without modifying test files.";
            var outcome = await queen
                .RunAsync(Ulid.New(), goal, _fixtureDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, outcome.Result,
                $"Expected Success; got {outcome.Result}. Critic notes: {outcome.CriticNotes}");
            var patched = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);

            var diffJson = await File.ReadAllTextAsync(
                Path.Combine(runStore.RunDirectory(outcome.RunId), "diff.json")).ConfigureAwait(false);
            var diff = JsonSerializer.Deserialize<DiffSnapshot>(diffJson, AQueen.Types.Serialization.AQueenJson.Options);
            Assert.AreEqual(1, diff.Entries.Count);
            Assert.AreEqual("src/Calculator.cs", diff.Entries[0].Path);
            Assert.AreEqual(_originalCalculator, diff.Entries[0].BeforeContent);
            Assert.AreEqual(patched, diff.Entries[0].AfterContent);

            var criticPrompt = ((TextBlock)criticRequest.Messages[0].Content[0]).Text;
            StringAssert.Contains(criticPrompt, "File changes (1 file(s)):");
            Assert.AreEqual(1, graderCalls);
            Assert.AreEqual(SemanticGrade.Pass, outcome.SemanticGrade);
        }

        // AB#771: recall ARMED but the memory layer unreadable. The run must still
        // complete, but it must NOT read as a clean governed run — the operator asked
        // for memory governance and got none, so the Critic floor lifts and the review
        // prompt says so. Widest practical seam: the same real Queen + IdeAnt + fixture
        // as the happy-path test above, with only the recall component faulted.
        [TestMethod]
        public async Task Queen_RunAsync_ArmedRecallFails_LiftsCriticFloorAndTellsTheCritic()
        {
            ModelRequest criticRequest = null;
            var fakeGateway = new FakeModelGateway(req =>
            {
                if (string.Equals(req.CallerActorId, "critic", StringComparison.Ordinal))
                {
                    criticRequest = req;
                }
                return Respond(req);
            });
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(fakeGateway, runStore, new ThrowingMemoryRecall(isArmed: true));

            var goal = $"Make all tests in {_fixtureDir} pass without modifying test files.";
            var outcome = await queen
                .RunAsync(Ulid.New(), goal, _fixtureDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            // Best-effort still holds: a broken memory layer does not fail a valid run.
            Assert.AreEqual(OutcomeResult.Success, outcome.Result,
                $"Expected Success; got {outcome.Result}. Critic notes: {outcome.CriticNotes}");

            // The scripted Critic answered "pass"; the verdict is at least Concerns
            // because the floor lifted — exactly Concerns here, since the mechanical
            // floor was Pass. Without AB#771 this run reported a clean Pass.
            Assert.AreEqual(CriticVerdict.Concerns, outcome.CriticVerdict,
                $"Expected at least Concerns after an armed recall failure; got {outcome.CriticVerdict}.");

            Assert.IsNotNull(criticRequest, "the Critic must still have been consulted");
            var criticPrompt = ((TextBlock)criticRequest.Messages[0].Content[0]).Text;
            StringAssert.Contains(criticPrompt, "ARMED but UNAVAILABLE (IOException)");
            StringAssert.Contains(criticPrompt, "Memory-rule:");

            // No recall context was produced, so nothing was persisted.
            Assert.IsFalse(File.Exists(Path.Combine(runStore.RunDirectory(outcome.RunId), "recall.json")),
                "a failed recall must not write recall.json");
        }

        // AB#771 ablation purity: the DISARMED path must stay byte-identical even if the
        // recall component blows up. Nothing was armed, so nothing was lost.
        [TestMethod]
        public async Task Queen_RunAsync_DisarmedRecallFails_VerdictAndPromptUnaffected()
        {
            ModelRequest criticRequest = null;
            var fakeGateway = new FakeModelGateway(req =>
            {
                if (string.Equals(req.CallerActorId, "critic", StringComparison.Ordinal))
                {
                    criticRequest = req;
                }
                return Respond(req);
            });
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(fakeGateway, runStore, new ThrowingMemoryRecall(isArmed: false));

            var goal = $"Make all tests in {_fixtureDir} pass without modifying test files.";
            var outcome = await queen
                .RunAsync(Ulid.New(), goal, _fixtureDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            Assert.AreEqual(CriticVerdict.Pass, outcome.CriticVerdict,
                "a disarmed recall failure must not move the verdict");

            Assert.IsNotNull(criticRequest);
            var criticPrompt = ((TextBlock)criticRequest.Messages[0].Content[0]).Text;
            Assert.IsFalse(criticPrompt.Contains("Memory recall:", StringComparison.Ordinal),
                "no memory section in the disarmed prompt");
            Assert.IsFalse(criticPrompt.Contains("Memory provenance", StringComparison.Ordinal),
                "no provenance section in the disarmed prompt");
        }

        // AB#776 / ADR-0020 Phase 0: on the production score path an infrastructure outage
        // cannot turn a Stopped run whose every criterion passed into a Fail, however hard the
        // judge fails it. Today this holds only as a side effect of ADR-0015
        // (CombineScoreOnFloor reaches Fail only from a Fail floor), so it is pinned end to
        // end through the real Queen -> Critic wiring: any later score-path escalation band
        // would otherwise reopen AB#776 silently. Both judge shapes are covered: a zero
        // assessment, and a model that answers with the discrete "fail" verdict instead.
        [TestMethod]
        [DataRow(Critic.SubmitAssessmentTool)]
        [DataRow(Critic.SubmitVerdictTool)]
        public async Task Queen_RunAsync_StoppedAllPass_ArmedRecallFails_JudgeSaysFail_VerdictIsConcernsNotFail(string judgeTool)
        {
            // Arrange
            ModelRequest criticRequest = null;
            var gateway = new FakeModelGateway(req =>
            {
                if (string.Equals(req.CallerActorId, "critic", StringComparison.Ordinal))
                {
                    criticRequest = req;
                    return JudgeSaysFail(judgeTool);
                }
                return Respond(req);
            });
            var runStore = new RunStore(_runsRoot);
            var ant = new ScriptedAnt(StoppedAllPass([]));
            var queen = BuildQueen(gateway, runStore, new ThrowingMemoryRecall(isArmed: true), ant);

            // Act
            var outcome = await queen
                .RunAsync(Ulid.New(), $"Make all tests in {_fixtureDir} pass without modifying test files.", _fixtureDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Stopped, outcome.Result, "Precondition: the run stayed Stopped.");
            Assert.IsTrue(outcome.SuccessCriteria.All(c => c.Status == CriterionStatus.Pass),
                "Precondition: every criterion passed, so no mechanical Fail exists.");
            Assert.IsNotNull(criticRequest, "Precondition: the Critic's L2 judge was called.");
            StringAssert.Contains(criticRequest.Messages[0].Content.OfType<TextBlock>().Single().Text,
                "ARMED but UNAVAILABLE (IOException)", "Precondition: the outage reached the Critic.");
            Assert.AreEqual(CriticVerdict.Concerns, outcome.CriticVerdict,
                $"AB#776: a memory outage must not escalate to Fail on the production path. Notes: {outcome.CriticNotes}");
        }

        // AB#776 / ADR-0020 Phase 0: an AB#804 visibility gap (an edited file the judge was
        // never shown) cannot reach Fail on the production score path. Owner decision 4, revised:
        // visibility does not cap escalation on the discrete path, so this pins only the score
        // path, which escalates to Fail only from a Fail floor (ADR-0015). Recall is
        // disarmed, so the evidence floor is the only governance signal. The edit is a new
        // secret-pattern file: its content is never shown and an Added diff shows only the
        // path, so the real RubricEvidence + LedgerDiffSnapshotter count it as Unseen.
        [TestMethod]
        [DataRow(Critic.SubmitAssessmentTool)]
        [DataRow(Critic.SubmitVerdictTool)]
        public async Task Queen_RunAsync_StoppedAllPass_EditUnseenByJudge_JudgeSaysFail_VerdictIsConcernsNotFail(string judgeTool)
        {
            // Arrange
            const string secretPath = "src/lookup.key";
            const string secretContent = "1,2=3";
            var workDir = Path.Combine(_runsRoot, "work");
            CopyDirectory(_fixtureDir, workDir);
            await File.WriteAllTextAsync(Path.Combine(workDir, "src", "lookup.key"), secretContent).ConfigureAwait(false);
            ModelRequest criticRequest = null;
            var gateway = new FakeModelGateway(req =>
            {
                if (string.Equals(req.CallerActorId, "critic", StringComparison.Ordinal))
                {
                    criticRequest = req;
                    return JudgeSaysFail(judgeTool);
                }
                return Respond(req);
            });
            var runStore = new RunStore(_runsRoot);
            var ant = new ScriptedAnt(StoppedAllPass([EditEntry(secretPath, string.Empty, secretContent)]));
            var queen = BuildQueen(gateway, runStore, new ThrowingMemoryRecall(isArmed: false), ant);

            // Act
            var outcome = await queen
                .RunAsync(Ulid.New(), $"Make all tests in {workDir} pass without modifying test files.", workDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Stopped, outcome.Result, "Precondition: the run stayed Stopped.");
            Assert.IsTrue(outcome.SuccessCriteria.All(c => c.Status == CriterionStatus.Pass),
                "Precondition: every criterion passed, so no mechanical Fail exists.");
            Assert.IsNotNull(criticRequest, "Precondition: the Critic's L2 judge was called.");
            var prompt = criticRequest.Messages[0].Content.OfType<TextBlock>().Single().Text;
            StringAssert.Contains(prompt, $"  {secretPath}:\n    ... (content not shown: secret-pattern)\n",
                "Precondition: the judge was not shown the edited file.");
            Assert.IsFalse(prompt.Contains("Memory recall:", StringComparison.Ordinal),
                "Precondition: no memory outage; the evidence gap is the only lift source.");
            Assert.AreEqual(CriticVerdict.Concerns, outcome.CriticVerdict,
                $"AB#776: a visibility gap must not escalate to Fail on the production path. Notes: {outcome.CriticNotes}");
        }

        // ADR-0021 D3: a pause is not an end. The Queen returns the pause (RunPausedException)
        // before the Critic, grading, outcome.json and the acceptance record, so nothing records
        // the run as finished and a resume can still complete it.
        [TestMethod]
        public async Task Queen_RunAsync_AntPaused_ThrowsThePause_AndWritesNoOutcomeOrAcceptance()
        {
            // Arrange
            var criticCalled = false;
            var gateway = new FakeModelGateway(req =>
            {
                criticCalled |= string.Equals(req.CallerActorId, "critic", StringComparison.Ordinal);
                return Respond(req);
            });
            var runStore = new RunStore(_runsRoot);
            var ant = new ScriptedAnt(StoppedAllPass([]) with
            {
                FailureHandling = StopHandling(StopCondition.AwaitingInputTimedOut),
                Pause = new AntPause(2, "which db?"),
            });
            var queen = BuildQueen(gateway, runStore, new ThrowingMemoryRecall(isArmed: false), ant);
            var runId = Ulid.New();

            // Act
            var paused = await Assert.ThrowsExactlyAsync<AQueen.App.Engine.Exceptions.RunPausedException>(
                () => queen.RunAsync(runId, $"Make all tests in {_fixtureDir} pass without modifying test files.", _fixtureDir, null, CancellationToken.None))
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, paused.Step);
            Assert.AreEqual("which db?", paused.Question);
            Assert.IsFalse(runStore.HasOutcome(runId), "a pause writes no outcome.json");
            Assert.IsFalse(File.Exists(Path.Combine(runStore.RunDirectory(runId), "acceptance.json")), "a pause writes no acceptance record");
            Assert.IsFalse(criticCalled, "a pause is not reviewed");
        }

        private static AntRunResult StoppedAllPass(IReadOnlyList<ExecutionLedgerEntry> ledger) => new(
            OutcomeResult.Stopped, 3, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], ledger,
            StopHandling(StopCondition.MaxStepsExceeded));

        private static ModelResponse JudgeSaysFail(string judgeTool) => judgeTool switch
        {
            Critic.SubmitAssessmentTool => CriticTestBuilders.SubmitAssessmentResponse(0.0, "fail: the run should be rejected"),
            Critic.SubmitVerdictTool => CriticTestBuilders.SubmitVerdictResponse("fail", "the run should be rejected"),
            _ => throw new ArgumentOutOfRangeException(nameof(judgeTool), judgeTool, "unknown judge tool"),
        };

        private static ExecutionLedgerEntry EditEntry(string path, string before, string after)
        {
            var entry = CriticTestBuilders.EditFileLedgerEntry(path);
            var input = JsonSerializer.SerializeToElement(new { path, oldContent = before, newContent = after });
            return entry with { ChosenAction = entry.ChosenAction with { Input = input } };
        }

        // AB#771: cancellation is not a degraded-memory signal. An OCE out of the memory
        // read aborts the run instead of being laundered into a floor lift. Assignable,
        // not exact: the real read surface (MemoryStore.cs:49 File.ReadAllLinesAsync)
        // throws the DERIVED TaskCanceledException, which the Queen.cs exception filter
        // excludes by inheritance — an exact-type assertion would pin a shape production
        // does not produce.
        [TestMethod]
        public async Task Queen_RunAsync_RecallCancelled_PropagatesOperationCanceled()
        {
            using var cts = new CancellationTokenSource();
            var fakeGateway = new FakeModelGateway(Respond);
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(fakeGateway, runStore, new CancellingMemoryRecall(cts));

            var goal = $"Make all tests in {_fixtureDir} pass without modifying test files.";

            await Assert.ThrowsAsync<OperationCanceledException>(
                () => queen.RunAsync(Ulid.New(), goal, _fixtureDir, null, cts.Token))
                .ConfigureAwait(false);
        }

        // AB#771: the PERSIST leg, previously unpinned. The recall READ succeeds and the
        // real RunStore write then meets an already-cancelled token, producing the derived
        // TaskCanceledException (RunStore.cs:58 File.WriteAllTextAsync). It must abort the
        // run, not become a degraded-memory signal.
        [TestMethod]
        public async Task Queen_RunAsync_RecallPersistCancelled_PropagatesDerivedTaskCanceled()
        {
            using var cts = new CancellationTokenSource();
            var fakeGateway = new FakeModelGateway(Respond);
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(fakeGateway, runStore, new OneClaimMemoryRecall(cts), new RecordingAnt());

            var goal = $"Make all tests in {_fixtureDir} pass without modifying test files.";

            var ex = await Assert.ThrowsAsync<OperationCanceledException>(
                () => queen.RunAsync(Ulid.New(), goal, _fixtureDir, null, cts.Token))
                .ConfigureAwait(false);

            Assert.IsInstanceOfType<TaskCanceledException>(ex,
                "the persist leg surfaces the derived type; the filter must exclude it by inheritance");
        }

        // AB#771: a successful READ whose PERSIST fails must discard the claims. The
        // invariant is "the ant used memory => recall.json exists" — keeping the claims
        // after a failed write would trade a fail-closed illumination loss for a fail-open
        // corruption of the AB#745 memory-FC attribution join.
        [TestMethod]
        public async Task Queen_RunAsync_RecallPersistFails_AntGetsNullAndNoRecallJson()
        {
            var fakeGateway = new FakeModelGateway(Respond);
            var runStore = new RunStore(_runsRoot);
            var ant = new RecordingAnt();
            var runId = Ulid.New();

            // RunStore is sealed, so the persist failure is injected through the real
            // filesystem: a DIRECTORY squatting on recall.json's path makes the write throw.
            var recallPath = Path.Combine(runStore.RunDirectory(runId), "recall.json");
            Directory.CreateDirectory(recallPath);

            var queen = BuildQueen(fakeGateway, runStore, new OneClaimMemoryRecall(), ant);

            var goal = $"Make all tests in {_fixtureDir} pass without modifying test files.";
            var outcome = await queen
                .RunAsync(runId, goal, _fixtureDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsTrue(ant.Invoked, "the run must still reach the ant");
            Assert.IsNull(ant.SeenRecall,
                "a failed persist must discard the claims, or the ant uses memory that recall.json does not record");
            Assert.IsFalse(File.Exists(recallPath), "no recall.json was written");
            Assert.AreEqual(CriticVerdict.Concerns, outcome.CriticVerdict,
                "an armed recall that produced no usable context still lifts the floor");
        }

        // AB#794: the Queen copies the promotion marker onto the persisted Outcome, both
        // when the Ant's terminal re-verify promoted the run and when the Queen's own
        // reference-test reconciliation promotes a VerificationFailed Ant result.
        [TestMethod]
        public async Task Queen_RunAsync_AntPromotedRun_PersistsPromotedFrom()
        {
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 3, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null,
                PromotedFrom: StopCondition.Stuck));

            var (outcome, json) = await RunScriptedQueenAsync(ant).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            Assert.AreEqual(StopCondition.Stuck, outcome.PromotedFrom);
            Assert.AreEqual("stuck", json["promotedFrom"]?.GetValue<string>(), "outcome.json must carry the marker");
        }

        [TestMethod]
        public async Task Queen_RunAsync_QueenPromotedRun_PersistsPromotedFrom()
        {
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Failure, 3, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [],
                VerificationFailedHandling()));

            var (outcome, json) = await RunScriptedQueenAsync(ant).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, outcome.Result, "Precondition: the Queen promoted the Failure.");
            Assert.IsNull(outcome.FailureHandling);
            Assert.AreEqual(StopCondition.VerificationFailed, outcome.PromotedFrom);
            Assert.AreEqual("verificationFailed", json["promotedFrom"]?.GetValue<string>(), "outcome.json must carry the marker");
        }

        [TestMethod]
        public async Task Queen_RunAsync_PlainSuccess_PersistsNoPromotedFrom()
        {
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));

            var (outcome, json) = await RunScriptedQueenAsync(ant).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            Assert.IsNull(outcome.PromotedFrom);
            Assert.IsFalse(json.ContainsKey("promotedFrom"), "an unpromoted outcome.json omits the field");
        }

        // ADR-0023 Phase 1: the lane is resolved and recorded; every governed run executes Full.
        [TestMethod]
        public async Task Queen_RunAsync_NoProjectHint_RecordsFullAtMediumRisk()
        {
            // Act
            var (outcome, json) = await RunScriptedQueenAsync(new ScriptedAnt(PlainSuccess())).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(GovernanceLane.Full, outcome.Lane);
            Assert.AreEqual(GovernanceLane.Full, outcome.ResolvedLane);
            Assert.AreEqual(RiskClass.Medium, outcome.EffectiveRiskClass);
            Assert.AreEqual(0, outcome.RiskFloorRules.Count);
            Assert.AreEqual("Full", json["lane"]?.GetValue<string>());
            Assert.AreEqual("Full", json["resolvedLane"]?.GetValue<string>());
            Assert.AreEqual("medium", json["effectiveRiskClass"]?.GetValue<string>());
            Assert.AreEqual(0, json["riskFloorRules"]?.AsArray().Count);
        }

        [TestMethod]
        [DataRow("none")]
        [DataRow("low")]
        [DataRow("medium")]
        [DataRow("high")]
        public async Task Queen_RunAsync_AnyProjectHint_StillRunsTheFullLane(string hintName)
        {
            // Arrange
            RiskClass? hint = hintName == "none" ? null : Enum.Parse<RiskClass>(hintName, ignoreCase: true);
            var criticCalls = 0;
            var gateway = new FakeModelGateway(req =>
            {
                if (string.Equals(req.CallerActorId, "critic", StringComparison.Ordinal))
                {
                    criticCalls++;
                }
                return Respond(req);
            });
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(
                gateway, runStore, new ThrowingMemoryRecall(isArmed: false), new ScriptedAnt(PlainSuccess()),
                riskHints: new FixedRiskHint(hint));
            var runId = Ulid.New();

            // Act
            var outcome = await queen
                .RunAsync(runId, $"Make all tests in {_fixtureDir} pass without modifying test files.", _fixtureDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            var decision = JsonSerializer.Deserialize<AQueen.Types.Acceptance.AcceptanceDecision>(
                await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "acceptance.json")).ConfigureAwait(false),
                AQueen.Types.Serialization.AQueenJson.Options);
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            Assert.AreEqual(GovernanceLane.Full, outcome.Lane, "the Light-lane switch is off");
            Assert.IsTrue(criticCalls > 0, "the L2 judge runs on every lane");
            Assert.IsNotNull(decision.GateL2, "the acceptance decision still carries the L2 gate");
            Assert.AreEqual(hint == RiskClass.Low ? GovernanceLane.Light : GovernanceLane.Full, outcome.ResolvedLane);
            Assert.AreEqual(hint ?? RiskClass.Medium, outcome.EffectiveRiskClass);
        }

        [TestMethod]
        public async Task Queen_RunAsync_LowProjectHint_RecordsTheShadowLaneInOutcomeJsonAndMarkdown()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), new ScriptedAnt(PlainSuccess()),
                riskHints: new FixedRiskHint(RiskClass.Low));
            var runId = Ulid.New();

            // Act
            await queen
                .RunAsync(runId, $"Make all tests in {_fixtureDir} pass without modifying test files.", _fixtureDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            var runDir = runStore.RunDirectory(runId);
            var json = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(runDir, "outcome.json")).ConfigureAwait(false))!.AsObject();
            var md = await File.ReadAllTextAsync(Path.Combine(runDir, "outcome.md")).ConfigureAwait(false);
            Assert.AreEqual("Full", json["lane"]?.GetValue<string>());
            Assert.AreEqual("Light", json["resolvedLane"]?.GetValue<string>());
            Assert.AreEqual("low", json["effectiveRiskClass"]?.GetValue<string>());
            StringAssert.Contains(md, "- **Lane:** Full");
            StringAssert.Contains(md, "- **Resolved lane:** Light (effective risk Low, floor rules none)");
        }

        [TestMethod]
        public async Task Queen_RunAsync_HintLookupFails_ResolvesWithNoHint()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), new ScriptedAnt(PlainSuccess()),
                riskHints: new ThrowingRiskHint());

            // Act
            var outcome = await queen
                .RunAsync(Ulid.New(), $"Make all tests in {_fixtureDir} pass without modifying test files.", _fixtureDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, "a failed hint read never fails the run");
            Assert.AreEqual(GovernanceLane.Full, outcome.ResolvedLane);
            Assert.AreEqual(RiskClass.Medium, outcome.EffectiveRiskClass);
        }

        private static AntRunResult PlainSuccess() => new(
            OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null);

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task Queen_RunAsync_StoppedRun_PersistsClaimedDoneBeforeStop(bool claimed)
        {
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Stopped, 3, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Fail)], [],
                StopHandling(StopCondition.MaxStepsExceeded),
                ClaimedDoneBeforeStop: claimed));

            var (outcome, json) = await RunScriptedQueenAsync(ant).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Stopped, outcome.Result);
            Assert.AreEqual(claimed, outcome.ClaimedDoneBeforeStop);
            Assert.AreEqual(claimed, json["claimedDoneBeforeStop"]?.GetValue<bool>(), "outcome.json must carry the signal, false included");
        }

        [TestMethod]
        public async Task Queen_RunAsync_QueenPromotedRun_DropsClaimedDoneBeforeStop()
        {
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Failure, 3, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [],
                VerificationFailedHandling(),
                ClaimedDoneBeforeStop: true));

            var (outcome, json) = await RunScriptedQueenAsync(ant).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, outcome.Result, "Precondition: the Queen promoted the Failure.");
            Assert.IsNull(outcome.ClaimedDoneBeforeStop);
            Assert.IsFalse(json.ContainsKey("claimedDoneBeforeStop"), "a successful outcome.json omits the field");
        }

        // AB#800: the reference runner mirrors holdout tests into <workingDir>/tests/ before
        // the Critic runs, so the visible-test snapshot must be taken before it. A copy of
        // the fixture keeps the mirrored file out of the repo's SampleProject.
        [TestMethod]
        public async Task Queen_RunAsync_CriticVisibleTests_ExcludeMirroredHoldoutTests()
        {
            var workDir = Path.Combine(_runsRoot, "work");
            CopyDirectory(_fixtureDir, workDir);
            ModelRequest criticRequest = null;
            var gateway = new FakeModelGateway(request =>
            {
                if (string.Equals(request.CallerActorId, "critic", StringComparison.Ordinal))
                {
                    criticRequest = request;
                }
                return Respond(request);
            });
            var runStore = new RunStore(_runsRoot);
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            var queen = BuildQueen(gateway, runStore, new ThrowingMemoryRecall(isArmed: false), ant, new HoldoutMirroringRunner());

            await queen
                .RunAsync(Ulid.New(), $"Make all tests in {workDir} pass without modifying test files.", workDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsTrue(File.Exists(Path.Combine(workDir, "tests", HoldoutMirroringRunner.FileName)),
                "Precondition: the runner mirrored a holdout file before the Critic ran.");
            Assert.IsNotNull(criticRequest, "the Critic's L2 judge was called");
            var prompt = criticRequest.Messages[0].Content.OfType<TextBlock>().Single().Text;
            StringAssert.Contains(prompt, "\nVisible tests (unchanged by the run):\n  tests/CalculatorTests.cs:\n");
            Assert.IsFalse(prompt.Contains(HoldoutMirroringRunner.Marker, StringComparison.Ordinal),
                "a mirrored holdout test must not reach the judge as a visible test");
            StringAssert.EndsWith(criticRequest.SystemPrompt[0].Text, Critic.TestGamingRules);
        }

        // AB#812: a governed run records each stage it actually runs, in order, to
        // progress.json. Disarmed recall, no diff and a clean Success skip Recall,
        // Grading and Healing.
        [TestMethod]
        public async Task Queen_RunAsync_PlainSuccess_RecordsGovernedPhasesInOrder()
        {
            // Retrieve
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));

            // Capture
            var phases = await RunAndReadPhasesAsync(ant, new ThrowingMemoryRecall(isArmed: false)).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Acting, RunPhase.ReferenceTests, RunPhase.DomainChecks, RunPhase.Diff, RunPhase.Critic },
                phases);
        }

        [TestMethod]
        public async Task Queen_RunAsync_FailedRun_RecordsHealingAfterCritic()
        {
            // Retrieve
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Stopped, 3, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Fail)], [],
                StopHandling(StopCondition.MaxStepsExceeded)));

            // Capture
            var phases = await RunAndReadPhasesAsync(ant, new ThrowingMemoryRecall(isArmed: false)).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Acting, RunPhase.ReferenceTests, RunPhase.DomainChecks, RunPhase.Diff, RunPhase.Critic, RunPhase.Healing },
                phases);
        }

        [TestMethod]
        public async Task Queen_RunAsync_ArmedRecallAndDiff_RecordsRecallAndGrading()
        {
            // Retrieve — armed recall (its failure is best-effort) and a one-file diff on
            // a Success run, so both optional stages run.
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));

            // Capture
            var phases = await RunAndReadPhasesAsync(
                ant, new ThrowingMemoryRecall(isArmed: true), new OneFileDiffSnapshotter()).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Recall, RunPhase.Acting, RunPhase.ReferenceTests, RunPhase.DomainChecks, RunPhase.Diff, RunPhase.Critic, RunPhase.Grading },
                phases);
        }

        // The dispatcher owns the two stages outside the Queen: Memory (governed only)
        // then Finished, recorded into the same per-scope history the Queen wrote.
        [TestMethod]
        public async Task RunModeDispatcher_Governed_RecordsMemoryThenFinishedAfterQueenStages()
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var phaseRecorder = new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance);
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            var services = new ServiceCollection();
            services.AddSingleton(BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), ant, phaseRecorder: phaseRecorder));
            services.AddSingleton<IRunPhaseRecorder>(phaseRecorder);
            services.AddSingleton<IMemoryWriter>(new MemoryWriter(
                new MemoryStore(Path.Combine(_runsRoot, "memory")), TimeProvider.System));
            using var provider = services.BuildServiceProvider();
            var runId = Ulid.New();

            // Capture
            await new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance)
                .DispatchAsync(
                    RunMode.Governed, runId, $"Make all tests in {_fixtureDir} pass without modifying test files.",
                    _fixtureDir, null, provider, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            var progress = runStore.TryReadProgress(runId);
            Assert.IsNotNull(progress);
            Assert.AreEqual(RunPhase.Finished, progress.Phase);
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Acting, RunPhase.ReferenceTests, RunPhase.DomainChecks, RunPhase.Diff, RunPhase.Critic, RunPhase.Memory, RunPhase.Finished },
                progress.History.Select(m => m.Phase).ToArray());
        }

        // AB#774 + AB#775: one corrupt mid-file line makes the armed recall throw. The
        // reason must reach the persisted Outcome, and the outage-lifted Concerns verdict
        // must not enter the corpus as task learning. The writer reads the same store
        // first, so the write fails too, and that failure is recorded without moving the
        // verdict.
        [TestMethod]
        public async Task RunModeDispatcher_Governed_CorruptMidFileMemoryLine_PersistsReasonAndKeepsOutageOutOfCorpus()
        {
            // Retrieve
            var memoryRoot = Path.Combine(_runsRoot, "memory");
            Directory.CreateDirectory(memoryRoot);
            var storePath = Path.Combine(memoryRoot, "store.jsonl");
            var validEvent = new MemoryEvent(
                EventId: Ulid.New(),
                SourceRunId: Ulid.New(),
                Kind: MemoryEventKind.Decision,
                Subject: "an earlier goal",
                Reason: "post-verify governed outcome",
                Content: JsonDocument.Parse("{\"result\":\"Success\"}").RootElement,
                RecordedAt: DateTimeOffset.UnixEpoch);
            await File.WriteAllTextAsync(
                storePath,
                "{not json\n" + JsonSerializer.Serialize(validEvent, AQueen.Types.Serialization.AQueenJson.Options) + "\n").ConfigureAwait(false);
            var storeBefore = await File.ReadAllTextAsync(storePath).ConfigureAwait(false);

            var store = new MemoryStore(memoryRoot);
            var recall = new MemoryRecall(store, Options.Create(new RecallOptions { Enabled = true }));
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(ant, recall, new MemoryWriter(store, TimeProvider.System));
            using var _ = provider;
            var runId = Ulid.New();

            // Capture
            var outcome = await DispatchGovernedAsync(dispatcher, provider, runId, CancellationToken.None).ConfigureAwait(false);
            var persisted = await ReadPersistedOutcomeAsync(runStore, runId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(nameof(JsonException), outcome.MemoryUnavailableReason);
            Assert.AreEqual(nameof(JsonException), persisted.MemoryUnavailableReason,
                "the degradation reason must survive in outcome.json, not only in the host log");
            Assert.AreEqual(CriticVerdict.Concerns, persisted.CriticVerdict, "the AB#771 floor lift is unchanged");
            Assert.AreEqual(storeBefore, await File.ReadAllTextAsync(storePath).ConfigureAwait(false),
                "the outage-lifted verdict must not enter the corpus");
            Assert.AreEqual(nameof(JsonException), persisted.MemoryWriteFailure,
                "the failed post-run write must be recorded in the run's own artifacts");
        }

        // AB#775: a post-verdict write failure is recorded on outcome.json; the verdict the
        // Critic produced stays exactly as it was, and the run still finishes.
        [TestMethod]
        public async Task RunModeDispatcher_Governed_MemoryWriteFails_RecordsFailureAndKeepsVerdict()
        {
            // Retrieve
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(
                ant, new ThrowingMemoryRecall(isArmed: false), new FaultingMemoryWriter(new IOException("disk full")));
            using var _ = provider;
            var runId = Ulid.New();

            // Capture
            var outcome = await DispatchGovernedAsync(dispatcher, provider, runId, CancellationToken.None).ConfigureAwait(false);
            var persisted = await ReadPersistedOutcomeAsync(runStore, runId).ConfigureAwait(false);
            var markdown = await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "outcome.md")).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(nameof(IOException), outcome.MemoryWriteFailure);
            Assert.AreEqual(nameof(IOException), persisted.MemoryWriteFailure);
            Assert.AreEqual(CriticVerdict.Pass, persisted.CriticVerdict, "a post-verdict write failure must not move the verdict");
            Assert.AreEqual(OutcomeResult.Success, persisted.Result);
            Assert.AreEqual(outcome.CriticNotes, persisted.CriticNotes);
            Assert.IsNull(persisted.MemoryUnavailableReason);
            StringAssert.Contains(markdown, "- **Memory write failed:** IOException\n");
            Assert.AreEqual(RunPhase.Finished, runStore.TryReadProgress(runId)!.Phase, "the run still completes");
        }

        // AB#776 / ADR-0020 Phase 3: the cause classes reach outcome.json and outcome.md, so
        // the bench can report over-rejection with and without infrastructure-tainted runs.
        [TestMethod]
        public async Task RunModeDispatcher_Governed_MemoryOutage_PersistsInfrastructureCauseClass()
        {
            // Retrieve
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(ant, new ThrowingMemoryRecall(isArmed: true));
            using var _ = provider;
            var runId = Ulid.New();

            // Capture
            await DispatchGovernedAsync(dispatcher, provider, runId, CancellationToken.None).ConfigureAwait(false);
            var persisted = await ReadPersistedOutcomeAsync(runStore, runId).ConfigureAwait(false);
            var markdown = await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "outcome.md")).ConfigureAwait(false);
            var json = await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "outcome.json")).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { FloorCauseClass.Infrastructure }, persisted.FloorCauseClasses.ToArray());
            CollectionAssert.AreEqual(
                new[] { "infrastructure" },
                JsonDocument.Parse(json).RootElement.GetProperty("floorCauseClasses").EnumerateArray().Select(e => e.GetString()).ToArray());
            StringAssert.Contains(markdown, "- **Floor causes:** infrastructure\n");
        }

        [TestMethod]
        public async Task RunModeDispatcher_Governed_CleanRun_PersistsNoCauseClasses()
        {
            // Retrieve
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(ant);
            using var _ = provider;
            var runId = Ulid.New();

            // Capture
            await DispatchGovernedAsync(dispatcher, provider, runId, CancellationToken.None).ConfigureAwait(false);
            var persisted = await ReadPersistedOutcomeAsync(runStore, runId).ConfigureAwait(false);
            var markdown = await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "outcome.md")).ConfigureAwait(false);
            var json = await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "outcome.json")).ConfigureAwait(false);

            // Assert
            Assert.IsNull(persisted.FloorCauseClasses);
            Assert.IsFalse(json.Contains("floorCauseClasses", StringComparison.Ordinal));
            Assert.IsFalse(markdown.Contains("Floor causes", StringComparison.Ordinal));
        }

        // The dispatch token stays live, so only the write path's exception filter can keep
        // this OperationCanceledException from being recorded as a write failure.
        [TestMethod]
        public async Task RunModeDispatcher_Governed_MemoryWriteCancelled_Propagates()
        {
            // Retrieve
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(
                ant, new ThrowingMemoryRecall(isArmed: false), new FaultingMemoryWriter(new OperationCanceledException("shutdown")));
            using var _ = provider;
            var runId = Ulid.New();

            // Capture
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => DispatchGovernedAsync(dispatcher, provider, runId, CancellationToken.None)).ConfigureAwait(false);
            var persisted = await ReadPersistedOutcomeAsync(runStore, runId).ConfigureAwait(false);

            // Assert
            Assert.IsNull(persisted.MemoryWriteFailure, "cancellation is not a write failure");
        }

        // The returned outcome feeds the run index; when the outcome.json rewrite fails it must
        // not claim a MemoryWriteFailure that the canon on disk does not carry.
        [TestMethod]
        public async Task RunModeDispatcher_Governed_FailureRewriteFails_ReturnsOutcomeMatchingDisk()
        {
            // Retrieve
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            var runId = Ulid.New();
            var outcomePath = Path.Combine(new RunStore(_runsRoot).RunDirectory(runId), "outcome.json");
            var writer = new OutcomeLockingFaultingMemoryWriter(outcomePath);
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(ant, new ThrowingMemoryRecall(isArmed: false), writer);
            using var _ = provider;

            // Capture
            Outcome outcome;
            try
            {
                outcome = await DispatchGovernedAsync(dispatcher, provider, runId, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                writer.ReleaseLock();
            }
            var persisted = await ReadPersistedOutcomeAsync(runStore, runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(writer.Held, "precondition: the writer held outcome.json open during the rewrite");
            Assert.IsNull(persisted.MemoryWriteFailure, "precondition: the held reader blocked the rewrite");
            Assert.IsNull(outcome.MemoryWriteFailure, "the returned outcome must match outcome.json");
            Assert.AreEqual(persisted.CriticVerdict, outcome.CriticVerdict);
        }

        // Absence over fallback: a disarmed run whose memory write succeeds writes neither
        // field, so outcome.json and outcome.md keep their pre-AB#774 shape.
        [TestMethod]
        public async Task RunModeDispatcher_Governed_DisarmedCleanWrite_OmitsBothMemoryFields()
        {
            // Retrieve
            var ant = new ScriptedAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(ant);
            using var _ = provider;
            var runId = Ulid.New();

            // Capture
            await DispatchGovernedAsync(dispatcher, provider, runId, CancellationToken.None).ConfigureAwait(false);
            var runDir = runStore.RunDirectory(runId);
            var json = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(runDir, "outcome.json")).ConfigureAwait(false))!.AsObject();
            var markdown = await File.ReadAllTextAsync(Path.Combine(runDir, "outcome.md")).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(json.ContainsKey("memoryUnavailableReason"));
            Assert.IsFalse(json.ContainsKey("memoryWriteFailure"));
            Assert.IsFalse(markdown.Contains("Memory", StringComparison.Ordinal));
        }

        // AB#812: a run that throws instead of producing an outcome must not sit on its
        // last stage forever — cancellation of the RUN's token marks it Stopped, anything
        // else Failed (matching how RunExecutionService classifies the run) — and the
        // original exception still reaches RunExecutionService unchanged.
        [TestMethod]
        public async Task RunModeDispatcher_Governed_RunTokenCancelled_RecordsStoppedAndRethrows()
        {
            // Retrieve — the owner's stop cancels the run token while the ant is running.
            using var runCts = new CancellationTokenSource();
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(new CancellingAnt(runCts, "owner stop"));
            using var _ = provider;
            var runId = Ulid.New();

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => DispatchGovernedAsync(dispatcher, provider, runId, runCts.Token)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("owner stop", thrown.Message, "the run's own exception propagates, not a recorder one.");
            var progress = runStore.TryReadProgress(runId);
            Assert.IsNotNull(progress);
            Assert.AreEqual(RunPhase.Stopped, progress.Phase);
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Acting, RunPhase.Stopped },
                progress.History.Select(m => m.Phase).ToArray());
        }

        [TestMethod]
        public async Task RunModeDispatcher_Governed_TimeoutWithUncancelledRunToken_RecordsFailedAndRethrows()
        {
            // Retrieve — a model HttpClient timeout surfaces as TaskCanceledException while
            // the run token is untouched; RunExecutionService records that run Failed.
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(new ThrowingAnt(new TaskCanceledException("model call timed out")));
            using var _ = provider;
            var runId = Ulid.New();

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<TaskCanceledException>(
                () => DispatchGovernedAsync(dispatcher, provider, runId, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("model call timed out", thrown.Message, "the run's own exception propagates, not a recorder one.");
            var progress = runStore.TryReadProgress(runId);
            Assert.IsNotNull(progress);
            Assert.AreEqual(RunPhase.Failed, progress.Phase, "a timeout is not an owner stop.");
        }

        [TestMethod]
        public async Task RunModeDispatcher_Governed_AntThrows_RecordsFailedAndRethrows()
        {
            // Retrieve
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(new ThrowingAnt(new InvalidOperationException("ant blew up")));
            using var _ = provider;
            var runId = Ulid.New();

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => DispatchGovernedAsync(dispatcher, provider, runId, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("ant blew up", thrown.Message, "the run's own exception propagates, not a recorder one.");
            var progress = runStore.TryReadProgress(runId);
            Assert.IsNotNull(progress);
            Assert.AreEqual(RunPhase.Failed, progress.Phase);
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Acting, RunPhase.Failed },
                progress.History.Select(m => m.Phase).ToArray());
        }

        // ADR-0021 D3: a pause is no end, so the dispatcher records no terminal phase (and no
        // memory) for it; the pause propagates to the executor unchanged.
        [TestMethod]
        public async Task RunModeDispatcher_Governed_AntPaused_RecordsNoTerminalPhase_AndRethrowsThePause()
        {
            // Arrange
            var paused = StoppedAllPass([]) with
            {
                FailureHandling = StopHandling(StopCondition.AwaitingInputTimedOut),
                Pause = new AntPause(1, "which db?"),
            };
            var (dispatcher, provider, runStore) = BuildGovernedDispatch(new ScriptedAnt(paused));
            using var _ = provider;
            var runId = Ulid.New();

            // Act
            await Assert.ThrowsExactlyAsync<AQueen.App.Engine.Exceptions.RunPausedException>(
                () => DispatchGovernedAsync(dispatcher, provider, runId, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Acting },
                runStore.TryReadProgress(runId).History.Select(m => m.Phase).ToArray());
        }

        private (RunModeDispatcher Dispatcher, ServiceProvider Provider, RunStore RunStore) BuildGovernedDispatch(
            IExecutionAnt ant, IMemoryRecall recall = null, IMemoryWriter writer = null)
        {
            var runStore = new RunStore(_runsRoot);
            var phaseRecorder = new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance);
            var services = new ServiceCollection();
            services.AddSingleton(BuildQueen(
                new FakeModelGateway(Respond), runStore, recall ?? new ThrowingMemoryRecall(isArmed: false), ant, phaseRecorder: phaseRecorder));
            services.AddSingleton(runStore);
            services.AddSingleton<IRunPhaseRecorder>(phaseRecorder);
            services.AddSingleton<IMemoryWriter>(writer ?? new MemoryWriter(
                new MemoryStore(Path.Combine(_runsRoot, "memory")), TimeProvider.System));
            return (new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance), services.BuildServiceProvider(), runStore);
        }

        private static async Task<Outcome> ReadPersistedOutcomeAsync(RunStore runStore, Ulid runId)
            => JsonSerializer.Deserialize<Outcome>(
                await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "outcome.json")).ConfigureAwait(false),
                AQueen.Types.Serialization.AQueenJson.Options);

        private sealed class FaultingMemoryWriter(Exception exception) : IMemoryWriter
        {
            public Task<MemoryWriteResult> RecordAsync(
                Ulid sourceRunId, MemoryEventKind kind, string subject, string reason, JsonElement content, CancellationToken ct)
                => Task.FromException<MemoryWriteResult>(exception);
        }

        // Fails the write while holding outcome.json open with FileShare.Read, which makes the
        // RunStore swap (File.Replace) throw, as a concurrent reader without FileShare.Delete would.
        private sealed class OutcomeLockingFaultingMemoryWriter(string outcomePath) : IMemoryWriter
        {
            private FileStream _held;

            public bool Held => _held is not null;

            public Task<MemoryWriteResult> RecordAsync(
                Ulid sourceRunId, MemoryEventKind kind, string subject, string reason, JsonElement content, CancellationToken ct)
            {
                _held = new FileStream(outcomePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return Task.FromException<MemoryWriteResult>(new IOException("disk full"));
            }

            public void ReleaseLock() => _held?.Dispose();
        }

        private Task<Outcome> DispatchGovernedAsync(RunModeDispatcher dispatcher, IServiceProvider provider, Ulid runId, CancellationToken ct)
            => dispatcher.DispatchAsync(
                RunMode.Governed, runId, $"Make all tests in {_fixtureDir} pass without modifying test files.",
                _fixtureDir, null, provider, ct);

        // Models an owner stop landing mid-loop: the run token is cancelled, then the ant
        // observes it.
        private sealed class CancellingAnt(CancellationTokenSource runCts, string message) : IExecutionAnt
        {
            public Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext recall, CancellationToken ct)
            {
                runCts.Cancel();
                return Task.FromException<AntRunResult>(new OperationCanceledException(message, runCts.Token));
            }
        }

        // Fault injection: the ant's loop throws mid-run, after the Queen has persisted
        // the contract (so the run tree exists).
        private sealed class ThrowingAnt(Exception exception) : IExecutionAnt
        {
            public Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext recall, CancellationToken ct)
                => Task.FromException<AntRunResult>(exception);
        }

        private async Task<RunPhase[]> RunAndReadPhasesAsync(IExecutionAnt ant, IMemoryRecall recall, IDiffSnapshotter diffSnapshotter = null)
        {
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(new FakeModelGateway(Respond), runStore, recall, ant, diffSnapshotter: diffSnapshotter);
            var runId = Ulid.New();

            await queen
                .RunAsync(runId, $"Make all tests in {_fixtureDir} pass without modifying test files.", _fixtureDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            var progress = runStore.TryReadProgress(runId);
            Assert.IsNotNull(progress, "progress.json must exist after a governed run.");
            return [.. progress.History.Select(m => m.Phase)];
        }

        // A fixed one-file diff so the Queen's semantic-grading branch is reached without
        // a real edit loop.
        private sealed class OneFileDiffSnapshotter : IDiffSnapshotter
        {
            public DiffSnapshot Compute(Ulid runId, IReadOnlyList<ExecutionLedgerEntry> ledger)
                => new(runId, [new DiffEntry("src/Calculator.cs", DiffStatus.Modified, "before", "after", "x - y", "x + y")], Truncated: false);
        }

        private static void CopyDirectory(string source, string destination)
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(source, file);
                if (rel.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
                {
                    continue;
                }
                var target = Path.Combine(destination, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }

        // Stands in for ReferenceTestsRunner's mirror step: writes a holdout test into the
        // working dir's tests/ and leaves the criteria as the Ant reported them.
        private sealed class HoldoutMirroringRunner : IReferenceTestsRunner
        {
            public const string FileName = "HoldoutTests.cs";
            public const string Marker = "HOLDOUT-ONLY-ASSERTION";

            public async Task<IReadOnlyList<CriterionResult>> RunAsync(
                ExecutionContract contract, IReadOnlyList<CriterionResult> antCriteriaResults, CancellationToken ct)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(contract.Environment.WorkingDir, "tests", FileName), $"// {Marker}", ct).ConfigureAwait(false);
                return antCriteriaResults;
            }
        }

        private static FailureHandling StopHandling(StopCondition stopCondition)
            => VerificationFailedHandling() with { StopCondition = stopCondition };

        private async Task<(Outcome Outcome, JsonObject Json)> RunScriptedQueenAsync(IExecutionAnt ant)
        {
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), ant);
            var runId = Ulid.New();

            var outcome = await queen
                .RunAsync(runId, $"Make all tests in {_fixtureDir} pass without modifying test files.", _fixtureDir, null, CancellationToken.None)
                .ConfigureAwait(false);

            var json = JsonNode.Parse(
                await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "outcome.json")).ConfigureAwait(false))!.AsObject();
            return (outcome, json);
        }

        private static FailureHandling VerificationFailedHandling() => new(
            StopCondition: StopCondition.VerificationFailed,
            CapturedObservedState: new Observation("v1-ide-observation", JsonDocument.Parse("{}").RootElement),
            LastActions: [],
            VerificationFailure: null,
            EnvironmentSnapshotRef: string.Empty,
            LedgerRefs: [],
            EscalationTarget: "queen",
            HealerCandidate: true);

        [TestMethod]
        public async Task CapabilityConfigOverride_ChangesCompilerAndValidateBeforeExecuteGate()
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    [$"{ContractCompilerOptions.SectionName}:ActionCapabilities:RunTests"] = "AccessesSensitiveSystems",
                })
                .Build();
            using var provider = new ServiceCollection()
                .Configure<ContractCompilerOptions>(config.GetSection(ContractCompilerOptions.SectionName))
                .BuildServiceProvider();
            var options = provider.GetRequiredService<IOptions<ContractCompilerOptions>>();
            var compiler = ContractCompilerTests.NewCompiler(
                new FakeModelGateway(_ => ContractCompilerTests.CompileResponse(ContractCompilerTests.ValidDraft())),
                options);
            var queen = BuildQueen(new FakeModelGateway(Respond), new RunStore(_runsRoot), new ThrowingMemoryRecall(isArmed: false), compilerOptions: options);

            var outcome = await ContractCompilerTests.CompileAsync(compiler, "fix the parser").ConfigureAwait(false);
            var gate = await Assert.ThrowsExactlyAsync<ContractValidationException>(
                () => queen.RunAsync(Ulid.New(), "make the failing tests pass", _fixtureDir, null, CancellationToken.None))
                .ConfigureAwait(false);

            Assert.AreEqual(ActionCapability.AccessesSensitiveSystems, options.Value.ActionCapabilities[ActionKind.RunTests]);
            Assert.AreEqual(CompileRefusalCode.RuleOfTwoViolation, ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome).Code);
            Assert.IsTrue(
                gate.Violations.Any(v => v.Contains("rule of two", StringComparison.OrdinalIgnoreCase)),
                string.Join("; ", gate.Violations));
        }

        // Returns a fixed result so the Queen's Outcome mapping is observed without a loop.
        private sealed class ScriptedAnt(AntRunResult result) : IExecutionAnt
        {
            public Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext recall, CancellationToken ct)
                => Task.FromResult(result);
        }

        // Instance, not static: it now needs _runsRoot for the content store. All five
        // callers are instance test methods, so this is a smaller change than threading
        // the path through every call site.
        private Queen BuildQueen(FakeModelGateway gateway, RunStore runStore, IMemoryRecall recall, IExecutionAnt ant = null, IReferenceTestsRunner referenceRunner = null, IDiffSnapshotter diffSnapshotter = null, IRunPhaseRecorder phaseRecorder = null, IOptions<ContractCompilerOptions> compilerOptions = null, IRunRiskHintSource riskHints = null, bool lightLaneEnabled = false, ILightLaneAuditQueue audits = null, IRunAcceptanceRecorder acceptance = null, IOptions<GovernanceLaneOptions> laneOptions = null, BenchNonIsolatedSwitch benchSwitch = null)
        {
            ant ??= new IdeAnt(
                gateway,
                new ActionDispatcher(
                [
                    new ListFilesHandler(),
                    new ReadFileHandler(),
                    new EditFileHandler(),
                    new RunTestsHandler(),
                ]),
                runStore);
            var provenanceResolver = new MemoryProvenanceResolver(new RunStoreOutcomeProbe(runStore));
            phaseRecorder ??= new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance);
            compilerOptions ??= Options.Create(new ContractCompilerOptions());
            return new Queen(new Planner(), new Critic(gateway), new Healer(runStore), ant, runStore, new FileContentStore(_runsRoot), diffSnapshotter ?? new LedgerDiffSnapshotter(), new SemanticGrader(gateway), referenceRunner ?? new ReferenceTestsRunner(ReferenceTestsPolicy.Disabled, compilerOptions, NullLogger<ReferenceTestsRunner>.Instance), new DomainVerificationRunner([], []), recall, provenanceResolver, phaseRecorder, riskHints ?? FixedRiskHint.None, laneOptions ?? LightLanes.Switch(lightLaneEnabled), audits ?? LightLanes.Queue(runStore), compilerOptions, NoCompilerShadow.Instance, NoLiveCompiler.Instance, acceptance ?? new RecordingAcceptanceRecorder(), NullLogger<Queen>.Instance, benchSwitch);
        }

        // Fault injection, not a behavior mock: a corrupt log or an IO error is the
        // failure mode under test and no real MemoryStore can be coerced into it
        // deterministically.
        private sealed class ThrowingMemoryRecall : IMemoryRecall
        {
            public ThrowingMemoryRecall(bool isArmed) => IsArmed = isArmed;

            public bool IsArmed { get; }

            public Task<RecallContext> RecallAsync(string goal, CancellationToken ct)
                => Task.FromException<RecallContext>(new IOException("memory log is corrupt"));
        }

        // Models a shutdown landing while the store read is in flight: the cancellation
        // originates at the memory layer, exactly where the degraded-memory catch sits.
        private sealed class CancellingMemoryRecall : IMemoryRecall
        {
            private readonly CancellationTokenSource _cts;

            public CancellingMemoryRecall(CancellationTokenSource cts) => _cts = cts;

            public bool IsArmed => true;

            public Task<RecallContext> RecallAsync(string goal, CancellationToken ct)
            {
                _cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult<RecallContext>(null);
            }
        }

        // Read SUCCEEDS with one claim, so the Queen proceeds to the persist leg. The
        // optional CTS cancels first, which makes the real RunStore write throw.
        private sealed class OneClaimMemoryRecall : IMemoryRecall
        {
            private readonly CancellationTokenSource _cancelBeforeReturn;

            public OneClaimMemoryRecall(CancellationTokenSource cancelBeforeReturn = null)
                => _cancelBeforeReturn = cancelBeforeReturn;

            public bool IsArmed => true;

            public Task<RecallContext> RecallAsync(string goal, CancellationToken ct)
            {
                _cancelBeforeReturn?.Cancel();
                return Task.FromResult(new RecallContext([Claim()]));
            }

            private static RecalledClaim Claim() => new(
                EventId: Ulid.New(),
                SourceRunId: Ulid.New(),
                Kind: MemoryEventKind.Decision,
                Subject: "goal",
                Content: JsonDocument.Parse("{\"v\":1}").RootElement,
                RecordedAt: DateTimeOffset.UtcNow,
                ConflictsWith: [],
                SupersededCount: 0,
                Suspect: true);
        }

        // Captures what the Queen handed the ant. Returns an empty successful result so
        // the recall wiring is observed without a real loop or a dotnet test subprocess.
        private sealed class RecordingAnt : IExecutionAnt
        {
            public bool Invoked { get; private set; }

            public RecallContext SeenRecall { get; private set; }

            public Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext recall, CancellationToken ct)
            {
                Invoked = true;
                SeenRecall = recall;
                return Task.FromResult(new AntRunResult(
                    OutcomeResult.Success, 0, 0, FakeUsage(), [], [], null));
            }
        }

        // Scripted model behavior: read Calculator.cs, then edit it with the
        // operator fix, then stop. The critic request answers via the
        // submit_verdict tool — matches the Critic's tool-call protocol.
        private static ModelResponse Respond(ModelRequest request)
        {
            if (string.Equals(request.CallerActorId, "critic", StringComparison.Ordinal))
            {
                // ADR-0015: the Critic's L2 judge emits a SCORE, not a verdict. A
                // high score on a Pass floor leaves the combined verdict at Pass.
                var assessmentInput = new JsonObject
                {
                    ["score"] = 0.95,
                    ["rationale"] = "Operator typo fixed; tests green; tests/ untouched.",
                };
                return ToolUseResponse("call-assessment", "submit_assessment", assessmentInput,
                    "Goal met; work cleanly matches the goal.");
            }

            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

            if (priorToolCalls == 0)
            {
                // First decision: read the buggy source file.
                var input = new JsonObject { ["path"] = "src/Calculator.cs" };
                return ToolUseResponse("call-read", "read_file", input, "Reading Calculator.cs to find the bug.");
            }

            if (priorToolCalls == 1)
            {
                // We have read the file — its content is in the last tool result.
                var readContent = request.Messages
                    .SelectMany(m => m.Content)
                    .OfType<ToolResultBlock>()
                    .Last()
                    .Output
                    .GetProperty("content")
                    .GetString() ?? string.Empty;

                var fixedContent = readContent.Replace("x - y", "x + y", StringComparison.Ordinal);
                var input = new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldContent"] = readContent,
                    ["newContent"] = fixedContent,
                };
                return ToolUseResponse("call-edit", "edit_file", input, "Fixing the operator typo: x - y should be x + y.");
            }

            // Tests should be green now — stop with no tool call.
            return TextResponse("Tests pass. Done.");
        }

        // Same script as Respond, but the fix lands through replace_in_file instead of
        // edit_file.
        private static ModelResponse RespondWithReplace(ModelRequest request)
        {
            if (string.Equals(request.CallerActorId, "critic", StringComparison.Ordinal))
            {
                return Respond(request);
            }

            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

            if (priorToolCalls == 0)
            {
                var input = new JsonObject { ["path"] = "src/Calculator.cs" };
                return ToolUseResponse("call-read", "read_file", input, "Reading Calculator.cs to find the bug.");
            }

            if (priorToolCalls == 1)
            {
                var input = new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "=> x - y;",
                    ["newString"] = "=> x + y;",
                };
                return ToolUseResponse("call-replace", "replace_in_file", input, "Fixing the operator typo.");
            }

            return TextResponse("Tests pass. Done.");
        }

        private static ModelResponse ToolUseResponse(string toolCallId, string toolName, JsonObject input, string thought)
        {
            return new ModelResponse(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content:
                [
                    new TextBlock(thought),
                    new ToolUseBlock(toolCallId, toolName, JsonSerializer.SerializeToElement(input)),
                ],
                StopReason: StopReason.ToolUse,
                Usage: FakeUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
        }

        private static ModelResponse TextResponse(string text)
        {
            return new ModelResponse(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: [new TextBlock(text)],
                StopReason: StopReason.EndTurn,
                Usage: FakeUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
        }

        private static ModelUsage FakeUsage() => new(
            InputTokens: 100,
            OutputTokens: 40,
            CacheReadTokens: 0,
            CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000300"));

        private static string LocateFixture()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AQueenApp.slnx")))
            {
                dir = dir.Parent;
            }
            if (dir is null)
            {
                throw new InvalidOperationException("Could not locate AQueenApp repo root from test base directory.");
            }
            return Path.Combine(dir.FullName, "tests", "Fixtures", "SampleProject");
        }
    }
}
