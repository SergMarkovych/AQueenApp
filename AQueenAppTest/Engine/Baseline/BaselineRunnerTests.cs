using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Baseline;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Baseline
{
    // AB#554: proves the A-prime ungoverned baseline runs with governance OFF and
    // that governance is absent BY CONSTRUCTION (BaselineRunner's ctor references
    // no governance service).
    [TestClass]
    public class BaselineRunnerTests
    {
        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-aprime-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            Directory.CreateDirectory(Path.Combine(_workingDir, "tests"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calculator.cs"), "x - y");
            File.WriteAllText(Path.Combine(_workingDir, "tests", "CalcTests.cs"), "original test");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        // Multi-step run with governance disabled returns an Outcome. The runner is
        // constructed from ONLY non-governance deps — the test would not compile if
        // BaselineRunner's ctor demanded a Critic / ReferenceTestsRunner / etc., so
        // this is the by-construction proof that governance services are absent.
        [TestMethod]
        public async Task RunAsync_MultiStep_GovernanceOff_ReturnsOutcome_NoGovernanceServices()
        {
            var gateway = new FakeModelGateway(ReadThenDone);
            var runner = BuildRunner(gateway);

            var outcome = await runner
                .RunAsync(Ulid.New(), "fix the calculator", _workingDir, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            // No Critic ran: the verdict is the inert un-reviewed default and the
            // notes say so; no semantic grade.
            Assert.AreEqual(CriticVerdict.Pass, outcome.CriticVerdict);
            StringAssert.Contains(outcome.CriticNotes, "no Critic review");
            Assert.IsNull(outcome.SemanticGrade);
            // The ungoverned run evaluated no success criteria.
            Assert.AreEqual(0, outcome.SuccessCriteria.Count);
        }

        // No tool call on step 2 => clean done: the step-1 read_file is in the
        // ledger, the run succeeds, and there is no nudge / no empty-criteria fail.
        [TestMethod]
        public async Task RunAsync_NoToolCall_IsCleanDone_LedgerHasStepOneAction()
        {
            var gateway = new FakeModelGateway(ReadThenDone);
            var ant = new BaselineAnt(gateway, BuildDispatcher());
            var contract = new BaselineContractBuilder().Build("fix the calculator", _workingDir, Ulid.New());

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result);
            Assert.IsNull(result.FailureHandling, "clean done must not produce FailureHandling.");
            Assert.AreEqual(1, result.Ledger.Count, "only the step-1 read_file should be in the ledger.");
            Assert.AreEqual(ActionKind.ReadFile, result.Ledger[0].ChosenAction.Kind);
            // The model was called exactly twice: step-1 (read_file) and step-2 (done).
            Assert.AreEqual(2, gateway.CallCount);
        }

        // The built contract carries empty governance fields and a non-empty
        // allow-list — the contract-level proof of the boundary table.
        [TestMethod]
        public void Build_Contract_HasEmptyGovernanceFields_AndNonEmptyAllowList()
        {
            var contract = new BaselineContractBuilder().Build("fix it", _workingDir, Ulid.New());

            Assert.AreEqual(0, contract.SuccessCriteria.Count, "A-prime has no success-criteria gate.");
            Assert.AreEqual(0, contract.ForbiddenActions.Count, "A-prime has no forbidden actions.");
            Assert.AreEqual(0, contract.FailureConditions.Count, "A-prime has no failure conditions.");
            Assert.AreEqual(0, contract.VerificationRules.Count, "A-prime has no verification rules.");
            Assert.IsTrue(contract.AllowedActions.Count > 0, "A-prime keeps allow-listed tools.");
            Assert.AreEqual("a-prime-baseline", contract.RuntimePolicyRef);
            // AskOwner is dropped — A-prime has no human gate.
            Assert.IsFalse(contract.AllowedActions.Any(a => a.Kind == ActionKind.AskOwner));
        }

        // A governed contract FORBIDS editing tests/** (Planner adds a
        // ForbiddenAction + a tests/**-excluding edit bound). Under A-prime the same
        // edit is ALLOWED: ForbiddenActions is empty and the edit bound is wide
        // enough to include tests/ (no production csproj => glob falls back, so we
        // assert the dispatcher does not block on a forbidden gate). Uses a REAL
        // ActionDispatcher against a temp working dir.
        [TestMethod]
        public async Task ForbiddenByGoverned_EditTests_IsAllowedUnderAPrime()
        {
            var dispatcher = BuildDispatcher();
            var contract = new BaselineContractBuilder().Build("edit a test", _workingDir, Ulid.New());

            // Widen the edit bound to ** so the path-glob check passes and we isolate
            // the forbidden gate (which is empty under A-prime). This mirrors how the
            // governed ActionDispatcher test isolates the forbidden gate.
            var loosened = contract with
            {
                AllowedActions = contract.AllowedActions
                    .Select(a => a.Kind == ActionKind.EditFile
                        ? new ActionDescriptor(a.Kind, a.Schema, [new PathGlobBound("**")])
                        : a)
                    .ToList(),
            };

            var testFile = Path.Combine(_workingDir, "tests", "CalcTests.cs");
            var current = await File.ReadAllTextAsync(testFile).ConfigureAwait(false);
            var input = new JsonObject
            {
                ["path"] = "tests/CalcTests.cs",
                ["oldContent"] = current,
                ["newContent"] = "edited by a-prime",
            };
            var action = new AgentAction(ActionKind.EditFile, JsonSerializer.SerializeToElement(input));

            // Under the governed contract this would throw ContractViolationException
            // ("forbidden-action"); under A-prime it succeeds and writes the file.
            var result = await dispatcher.DispatchAsync(action, loosened, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(ActionResultStatus.Ok, result.Status);
            var written = await File.ReadAllTextAsync(testFile).ConfigureAwait(false);
            Assert.AreEqual("edited by a-prime", written);
            // And the baseline contract carries no forbidden actions at all.
            Assert.AreEqual(0, contract.ForbiddenActions.Count);
        }

        // AB#812: A-prime records only its own three stages — none of the governed
        // Queen's Recall / ReferenceTests / DomainChecks / Critic / Grading / Healing.
        [TestMethod]
        public async Task RunAsync_RecordsOnlyPlanningActingDiffPhases()
        {
            // Retrieve
            var runner = BuildRunner(new FakeModelGateway(ReadThenDone));
            var runId = Ulid.New();

            // Capture
            await runner.RunAsync(runId, "fix the calculator", _workingDir, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var progress = new RunStore(_runsRoot).TryReadProgress(runId);
            Assert.IsNotNull(progress, "progress.json must exist after an A-prime run.");
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Acting, RunPhase.Diff },
                progress.History.Select(m => m.Phase).ToArray());
        }

        private BaselineRunner BuildRunner(FakeModelGateway gateway)
        {
            var ant = new BaselineAnt(gateway, BuildDispatcher());
            var runStore = new RunStore(_runsRoot);
            var diffSnapshotter = new LedgerDiffSnapshotter();
            return new BaselineRunner(new BaselineContractBuilder(), ant, runStore, diffSnapshotter, new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance));
        }

        private static ActionDispatcher BuildDispatcher()
            => new(
            [
                new AQueen.App.Engine.Ants.Ide.ListFilesHandler(),
                new AQueen.App.Engine.Ants.Ide.ReadFileHandler(),
                new AQueen.App.Engine.Ants.Ide.EditFileHandler(),
                new AQueen.App.Engine.Ants.Ide.ReplaceInFileHandler(),
                new AQueen.App.Engine.Ants.Ide.RunTestsHandler(),
            ]);

        // step 1: read_file (a real tool call dispatched through the sandbox).
        // step 2: no tool call -> the model is done (clean termination).
        private static ModelResponse ReadThenDone(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

            if (priorToolCalls == 0)
            {
                var input = new JsonObject { ["path"] = "src/Calculator.cs" };
                return ToolUseResponse("call-read", "read_file", input, "Reading Calculator.cs.");
            }

            return TextResponse("Done — the goal is achieved.");
        }

        private static ModelResponse ToolUseResponse(string toolCallId, string toolName, JsonObject input, string thought)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content:
                [
                    new TextBlock(thought),
                    new ToolUseBlock(toolCallId, toolName, JsonSerializer.SerializeToElement(input)),
                ],
                StopReason: StopReason.ToolUse,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private static ModelResponse TextResponse(string text)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: [new TextBlock(text)],
                StopReason: StopReason.EndTurn,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));
    }
}
