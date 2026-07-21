using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // T7 / AB#226: the human-in-the-loop approval gate in the IdeAnt loop.
    // Config-driven, default-OFF, fail-closed on deny/timeout. Drives the real
    // dispatcher + file handlers against the SampleProject fixture with only the
    // LLM and the approval gate faked, so the gate's effect on actual dispatch
    // (file written or not) and on the ledger is observed end-to-end.
    [TestClass]
    public class IdeAntApprovalGateTests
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
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task GatedEditAction_Approved_IsDispatched()
        {
            // edit_file is gated; the gate approves -> the edit must run and the
            // fixture file must be patched.
            var gate = new FakeApprovalGate(ApprovalDecision.Allow("approved by human"));
            var ant = BuildAnt(ReadThenEditThenStop, GateKinds(ActionKind.EditFile), gate);

            var result = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, gate.CallCount, "The gate should have been consulted exactly once (for the edit).");
            var patched = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            StringAssert.Contains(patched, "x + y", "Approved edit should have been dispatched and applied.");

            var editEntry = result.Ledger.FirstOrDefault(e => e.ChosenAction.Kind == ActionKind.EditFile);
            Assert.IsNotNull(editEntry, "Expected an edit_file ledger entry from the approved dispatch.");
            Assert.AreNotEqual("approval-gate", editEntry.ActorId, "Approved edit must be recorded as a normal action, not a denial.");
        }

        [TestMethod]
        public async Task GatedEditAction_Denied_IsNotDispatched_AndDenialRecorded()
        {
            // edit_file is gated; the gate denies -> fail closed: no edit, denial
            // entry with ActorId "approval-gate" in the ledger.
            var gate = new FakeApprovalGate(ApprovalDecision.Deny("approval_denied"));
            var ant = BuildAnt(ReadThenEditThenStop, GateKinds(ActionKind.EditFile), gate);

            var result = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            var afterRun = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            Assert.AreEqual(_originalCalculator, afterRun, "Denied edit must NOT have been dispatched (file unchanged).");

            var denial = result.Ledger.FirstOrDefault(e => e.ActorId == "approval-gate");
            Assert.IsNotNull(denial, "A denial ledger entry with ActorId 'approval-gate' must be recorded.");
            Assert.AreEqual(ActionKind.EditFile, denial.ChosenAction.Kind);
            Assert.AreEqual(ActionResultStatus.Error, denial.ActualResult.Status);
            Assert.AreEqual(VerificationStatus.Fail, denial.VerificationResult.Status);
            StringAssert.Contains(denial.ActualResult.Error, "approval_denied");
            Assert.AreEqual(OutcomeResult.Failure, result.Result, "A denied gated action fails the run closed.");
        }

        [TestMethod]
        public async Task GatedEditAction_Timeout_FailsClosed_AndRecorded()
        {
            // Timeout is mapped to denial by the gate (Comms fails closed on
            // timeout per its ADR-0003). Same fail-closed shape as an explicit deny.
            var gate = new FakeApprovalGate(ApprovalDecision.Deny("approval_timeout"));
            var ant = BuildAnt(ReadThenEditThenStop, GateKinds(ActionKind.EditFile), gate);

            var result = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            var afterRun = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            Assert.AreEqual(_originalCalculator, afterRun, "Timed-out gated edit must NOT have been dispatched.");

            var denial = result.Ledger.FirstOrDefault(e => e.ActorId == "approval-gate");
            Assert.IsNotNull(denial, "A fail-closed timeout must record a denial ledger entry.");
            StringAssert.Contains(denial.ActualResult.Error, "approval_timeout");
            Assert.AreEqual(OutcomeResult.Failure, result.Result);
        }

        [TestMethod]
        public async Task NonGatedAction_DefaultEmptyConfig_IsDispatchedUnchanged()
        {
            // Default-OFF: empty RequireApprovalForActionKinds means the gate is
            // never consulted and the edit dispatches exactly as before.
            var gate = new FakeApprovalGate(ApprovalDecision.Deny("should never be called"));
            var ant = BuildAnt(ReadThenEditThenStop, new ApprovalOptions(), gate);

            var patched0 = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            Assert.AreEqual(_originalCalculator, patched0);

            _ = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(0, gate.CallCount, "With gating off the gate must never be consulted.");
            var patched = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            StringAssert.Contains(patched, "x + y", "Ungated edit should dispatch and apply unchanged.");
        }

        private IdeAnt BuildAnt(
            Func<ModelRequest, ModelResponse> respond,
            ApprovalOptions approvalOptions,
            IApprovalGate gate)
        {
            var gateway = new FakeModelGateway(respond);
            var runStore = new RunStore(_runsRoot);
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new RunTestsHandler(),
            ]);
            return new IdeAnt(gateway, dispatcher, runStore, TimeProvider.System, gate, approvalOptions);
        }

        private static ApprovalOptions GateKinds(params ActionKind[] kinds)
            => new() { RequireApprovalForActionKinds = [.. kinds] };

        private static ExecutionContract IdeContract(string workingDir)
            => ContractFactory.IdeContract(workingDir);

        // Scripted model: read Calculator.cs, then edit it with the operator fix,
        // then stop. The edit is the gated action under test.
        private static ModelResponse ReadThenEditThenStop(ModelRequest request)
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

            if (priorToolCalls == 1)
            {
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
                return ToolUseResponse("call-edit", "edit_file", input, "Fixing the operator typo.");
            }

            return TextResponse("Done.");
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
                Usage: ZeroUsage(),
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
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
        }

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));

        private static string LocateFixture()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AQueenApp.slnx")))
            {
                dir = dir.Parent;
            }
            if (dir is null)
            {
                throw new InvalidOperationException("Could not locate repo root from test base directory.");
            }
            return Path.Combine(dir.FullName, "tests", "Fixtures", "SampleProject");
        }

        // Deterministic gate double — returns a scripted decision, counts calls.
        private sealed class FakeApprovalGate(ApprovalDecision decision) : IApprovalGate
        {
            public int CallCount { get; private set; }

            public Task<ApprovalDecision> RequestAsync(AgentAction action, ExecutionContract contract, CancellationToken ct)
            {
                CallCount++;
                return Task.FromResult(decision);
            }
        }
    }
}
