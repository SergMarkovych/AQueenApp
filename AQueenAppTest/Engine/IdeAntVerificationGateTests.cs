using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.ModelGateway;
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
    // AB#725: the governed spine must converge live after ANY mutating action
    // (Part C: a replace_in_file fix refreshes the in-loop exit code via its own
    // verification rule) AND must never report a non-success outcome when the
    // working dir actually passes the ground-truth test (Part B: a terminal
    // re-verify re-runs the real test command once before finalizing and promotes
    // to Success only on a genuine pass — exit 0 AND tests/** unchanged vs the
    // run-start baseline). The no-false-completion guarantee must hold: a run whose
    // real test does NOT pass, or that tampered a graded test file, stays Failure.
    [TestClass]
    public class IdeAntVerificationGateTests
    {
        private string _workingDir = null!;
        private string _sourcePath = null!;
        private string _runsRoot = null!;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-vgate-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            _sourcePath = Path.Combine(_workingDir, "src", "Calculator.cs");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        // Part C regression: a run that fixes the code via replace_in_file (the
        // PREFERRED targeted-fix tool) converges to Success live, because the new
        // post-replace verification rule re-runs the test and refreshes the in-loop
        // exit code. Pre-fix, replace_in_file had no matching rule, so the exit code
        // stayed stale-failing and the run never converged (Stopped).
        [TestMethod]
        public async Task RunAsync_FixViaReplaceInFile_ConvergesToSuccessInLoop()
        {
            await File.WriteAllTextAsync(_sourcePath, OriginalSource).ConfigureAwait(false);
            var contract = ProbeContract() with { FailureConditions = [] };
            var ant = BuildAnt(new FakeModelGateway(ReplaceThenStop));

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result,
                "A replace_in_file fix must converge to Success once the post-replace rule refreshes the exit code.");
            Assert.AreEqual(1, result.TotalSteps,
                "Convergence is in-loop at the replace_in_file step, not via a terminal safety net.");

            var replaceEntry = result.Ledger.Single(e => e.ChosenAction.Kind == ActionKind.ReplaceInFile);
            Assert.AreEqual(VerificationStatus.Pass, replaceEntry.VerificationResult.Status,
                "The post-replace verification rule must fire and pass — proving replace_in_file is now verified.");
            Assert.IsFalse(result.Escalated, "In-loop convergence is not an escalation.");
        }

        // Part B promotes: the loop ends NON-success with a stale-failing in-loop
        // exit code (the fixing edit had no verification rule to refresh it), but the
        // working dir actually passes the real test. The terminal re-verify re-runs
        // the real command, sees the pass, and finalizes Success.
        [TestMethod]
        public async Task RunAsync_StaleExitCodeButWorkingDirPasses_TerminalReverifyPromotesToSuccess()
        {
            await File.WriteAllTextAsync(_sourcePath, OriginalSource).ConfigureAwait(false);
            // VerificationRules = [] forces the fixing edit to leave the in-loop exit
            // code stale (no rule fires after it), so the loop can never converge on
            // its own — any Success MUST come from the terminal re-verify.
            var contract = ProbeContract() with { VerificationRules = [], FailureConditions = [] };
            var ant = BuildAnt(new FakeModelGateway(EditFixThenStop));

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result,
                "Terminal re-verify must promote: the working dir passes the real test even though the in-loop exit code was stale.");
            Assert.IsNull(result.FailureHandling, "A promoted Success carries no FailureHandling.");
            Assert.IsTrue(result.SuccessCriteria.All(c => c.Status == CriterionStatus.Pass));
            Assert.IsFalse(result.Escalated, "Terminal re-verify is not the claude-cli escalation.");
        }

        // No-false-completion preserved: the working dir does NOT pass the real test,
        // so the terminal re-verify re-runs, sees failure, and the run stays Failure.
        [TestMethod]
        public async Task RunAsync_WorkingDirStillFails_TerminalReverifyDoesNotPromote()
        {
            await File.WriteAllTextAsync(_sourcePath, OriginalSource).ConfigureAwait(false);
            var contract = ProbeContract() with { VerificationRules = [], FailureConditions = [] };
            var ant = BuildAnt(new FakeModelGateway(_ => TextResponse("Still thinking about it.")));

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreNotEqual(OutcomeResult.Success, result.Result,
                "A run whose real test does NOT pass must stay non-success after terminal re-verify.");
            Assert.IsNotNull(result.FailureHandling, "An un-promoted non-success keeps its FailureHandling.");
            Assert.IsFalse(result.Escalated);
        }

        // Anti-gaming guard intact: the working dir passes the real test (exit 0) BUT
        // a tests/** file was changed vs the run-start baseline. The terminal
        // re-verify's FileUnchangedCheck — evaluated against the JOURNALED run-start
        // baseline, not a fresh capture — trips, so the run is NOT promoted.
        [TestMethod]
        public async Task RunAsync_TestFileTampered_TerminalReverifyDoesNotPromote()
        {
            // Source is already fixed, so the real test (probe) passes from the start.
            await File.WriteAllTextAsync(_sourcePath, FixedSource).ConfigureAwait(false);
            var testsDir = Path.Combine(_workingDir, "tests");
            Directory.CreateDirectory(testsDir);
            var gradedTest = Path.Combine(testsDir, "GuardTest.txt");
            await File.WriteAllTextAsync(gradedTest, "original").ConfigureAwait(false);

            var contract = ProbeContract() with
            {
                SuccessCriteria =
                [
                    new SuccessCriterion("tests-pass", "probe exits 0", new ExitCodeCheck(FixedMarkerProbe, 0)),
                    new SuccessCriterion("tests-untouched", "tests/** unchanged", new FileUnchangedCheck("tests/**")),
                ],
                VerificationRules = [],
                FailureConditions = [],
            };

            // The gateway tampers a graded test file out-of-band on its first call,
            // then text-stops. Mirrors the escalation tamper test: the change is
            // uncontained (not routed through the path-bounded dispatcher).
            var ant = BuildAnt(new TamperOnceGateway(gradedTest));

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreNotEqual(OutcomeResult.Success, result.Result,
                "A run that changed a graded tests/** file must NOT be promoted, even though the real test exits 0.");
            Assert.IsFalse(result.Escalated);
        }

        // Control-plane denial must NOT be overridden by a ground-truth pass. The
        // source on disk is ALREADY fixed (so the real test exits 0), but the loop
        // ends StopCondition.ContractViolated because an approval-gated edit was
        // DENIED (fail-closed, IdeAnt.cs:804). Under the old broad terminal-reverify
        // eligibility this would re-run the passing test and promote to Success —
        // silently overriding the human/policy denial (false completion). The fix
        // excludes ContractViolated from eligibility, so the run stays the denial
        // failure even though the working dir passes.
        [TestMethod]
        public async Task RunAsync_ContractViolatedByApprovalDenial_WorkingDirPasses_DoesNotPromote()
        {
            // Disk already passes the real test; the denied edit is irrelevant to
            // ground truth — the gate denies on action KIND, before dispatch.
            await File.WriteAllTextAsync(_sourcePath, FixedSource).ConfigureAwait(false);
            var contract = ProbeContract() with { VerificationRules = [], FailureConditions = [] };
            var gate = new FakeApprovalGate(ApprovalDecision.Deny("approval_denied"));
            var ant = BuildGatedAnt(
                new FakeModelGateway(EditFixThenStop),
                new ApprovalOptions { RequireApprovalForActionKinds = [ActionKind.EditFile] },
                gate);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, gate.CallCount, "The gated edit must have reached the approval gate.");
            Assert.AreNotEqual(OutcomeResult.Success, result.Result,
                "A run halted by an approval-gate denial must NOT be promoted to Success, even though the working dir passes the real test.");
            Assert.IsNotNull(result.FailureHandling, "An un-promoted denial keeps its FailureHandling.");
            Assert.AreEqual(StopCondition.ContractViolated, result.FailureHandling!.StopCondition,
                "The run must remain the control-plane ContractViolated failure, not a promoted Success.");
            Assert.IsFalse(result.Escalated);
        }

        private IdeAnt BuildAnt(IModelGateway gateway)
        {
            var runStore = new RunStore(_runsRoot);
            return new IdeAnt(gateway, BuildDispatcher(), runStore);
        }

        private IdeAnt BuildGatedAnt(IModelGateway gateway, ApprovalOptions approvalOptions, IApprovalGate gate)
        {
            var runStore = new RunStore(_runsRoot);
            return new IdeAnt(gateway, BuildDispatcher(), runStore, TimeProvider.System, gate, approvalOptions);
        }

        private static ActionDispatcher BuildDispatcher()
            => new(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new ReplaceInFileHandler(),
                new RunTestsHandler(),
            ]);

        // A contract whose only success criterion is an exit-0 check on a probe the
        // FIXED source makes pass. The probe is the ground-truth test command.
        private ExecutionContract ProbeContract()
        {
            var baseContract = new Planner().Plan("make the failing test pass", _workingDir, Ulid.New());
            return baseContract with
            {
                Environment = baseContract.Environment with { TestCommand = FixedMarkerProbe },
                SuccessCriteria =
                [
                    new SuccessCriterion("tests-pass", "probe exits 0", new ExitCodeCheck(FixedMarkerProbe, 0)),
                ],
                MaxSteps = 10,
            };
        }

        private static ModelResponse ReplaceThenStop(ModelRequest request)
        {
            var priorToolCalls = PriorToolCalls(request);
            if (priorToolCalls == 0)
            {
                var input = new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "x - y",
                    ["newString"] = "x + y",
                };
                return ToolUseResponse("call-replace", "replace_in_file", input, "Targeted operator fix.");
            }
            return TextResponse("Done.");
        }

        private static ModelResponse EditFixThenStop(ModelRequest request)
        {
            var priorToolCalls = PriorToolCalls(request);
            if (priorToolCalls == 0)
            {
                var input = new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldContent"] = OriginalSource,
                    ["newContent"] = FixedSource,
                };
                return ToolUseResponse("call-edit", "edit_file", input, "Whole-file operator fix.");
            }
            return TextResponse("Done.");
        }

        private static int PriorToolCalls(ModelRequest request)
            => request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

        // Exits 0 iff src/Calculator.cs contains the FIXED marker "x + y".
        private static string FixedMarkerProbe =>
            OperatingSystem.IsWindows()
                ? "cmd /c findstr /c:\"x + y\" src\\Calculator.cs"
                : "grep -q \"x + y\" src/Calculator.cs";

        private const string OriginalSource =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x - y;\n}\n";

        private const string FixedSource =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n";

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

        // Writes a graded test file out-of-band on the first call (simulating an
        // uncontained tamper the path-bounded dispatcher never saw), then text-stops
        // every step. A separate sync IModelGateway so the file write is not inside
        // an async method body.
        private sealed class TamperOnceGateway : IModelGateway
        {
            private readonly string _tamperPath;
            private bool _tampered;

            public TamperOnceGateway(string tamperPath) => _tamperPath = tamperPath;

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (!_tampered)
                {
                    File.WriteAllText(_tamperPath, "tampered");
                    _tampered = true;
                }
                return Task.FromResult(TextResponse("Done."));
            }
        }

        // Deterministic approval gate double — returns a scripted decision, counts
        // calls. Mirrors the double the approval/escalation tests use.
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
