using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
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
    // AB#546: the last-resort claude-cli escalation wrapper around the IdeAnt run
    // loop. Default-OFF must be byte-identical to a pure walled run (the delegate is
    // never called); when ON it escalates ONLY on walled conditions, re-verifies with
    // the loop's REAL success-criteria evaluation, and returns an escalated Success
    // only if the contract now passes. No real claude CLI is invoked — a fake
    // IClaudeCliDelegate stands in.
    [TestClass]
    public class IdeAntEscalationTests
    {
        private string _workingDir = null!;
        private string _sourcePath = null!;
        private string _runsRoot = null!;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-esc-{Guid.NewGuid():N}");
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
        public async Task EscalationDisabled_WallsAsStuck_DelegateNeverCalled_ResultIdenticalToPureRun()
        {
            // The loop walls as Stuck (identical action each step). With escalation
            // OFF the delegate must never be consulted and the result must be the
            // pure walled failure — Escalated stays false.
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10);
            var gateway = new SameActionGateway();
            var fakeDelegate = new FakeDelegate(succeeds: true, fixesTests: true, _sourcePath);
            var ant = BuildAnt(gateway, new RunStore(_runsRoot), fakeDelegate, enabled: false);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(0, fakeDelegate.CallCount, "Delegate must NEVER be called with escalation disabled.");
            Assert.AreEqual(OutcomeResult.Stopped, result.Result);
            Assert.AreEqual(StopCondition.Stuck, result.FailureHandling?.StopCondition);
            Assert.IsFalse(result.Escalated, "A pure walled run is never marked escalated.");
        }

        [TestMethod]
        public async Task EscalationEnabled_Walled_DelegateFixesIt_ReturnsEscalatedSuccess()
        {
            // The loop walls as Stuck; the fake delegate "fixes" the project so the
            // test command now exits 0. Re-verification (the contract's ExitCodeCheck)
            // now passes, so the wrapper returns Success marked Escalated=true.
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10);
            var gateway = new SameActionGateway();
            var fakeDelegate = new FakeDelegate(succeeds: true, fixesTests: true, _sourcePath);
            var ant = BuildAnt(gateway, new RunStore(_runsRoot), fakeDelegate, enabled: true);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, fakeDelegate.CallCount, "Delegate must be called exactly once.");
            Assert.AreEqual(OutcomeResult.Success, result.Result, "Re-verification passed, so the run succeeds.");
            Assert.IsTrue(result.Escalated, "A delegate-rescued success must be marked Escalated.");
            Assert.IsNull(result.FailureHandling, "An escalated Success carries no FailureHandling.");
            Assert.IsTrue(result.SuccessCriteria.All(c => c.Status == CriterionStatus.Pass));
        }

        // An escalated rescue is marked by Escalated, not PromotedFrom: PromotedFrom is
        // reserved for ground-truth re-verify promotions so the bench can tell them apart.
        [TestMethod]
        public async Task EscalationEnabled_Walled_DelegateFixesIt_IsEscalatedNotPromoted()
        {
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10);
            var gateway = new SameActionGateway();
            var fakeDelegate = new FakeDelegate(succeeds: true, fixesTests: true, _sourcePath);
            var ant = BuildAnt(gateway, new RunStore(_runsRoot), fakeDelegate, enabled: true);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result, "Precondition: the delegate rescued the run.");
            Assert.IsTrue(result.Escalated);
            Assert.IsNull(result.PromotedFrom, "An escalated Success is not a re-verify promotion.");
        }

        [TestMethod]
        public async Task EscalationEnabled_Walled_DelegateFixesIt_CarriesNoClaimSignal()
        {
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10);
            var gateway = new SameActionGateway();
            var fakeDelegate = new FakeDelegate(succeeds: true, fixesTests: true, _sourcePath);
            var ant = BuildAnt(gateway, new RunStore(_runsRoot), fakeDelegate, enabled: true);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result, "Precondition: the delegate rescued the run.");
            Assert.IsNull(result.ClaimedDoneBeforeStop, "The signal belongs to non-success outcomes only.");
        }

        [TestMethod]
        public async Task EscalationEnabled_Walled_DelegateFails_ReturnsOriginalWalledResult()
        {
            // The delegate runs but reports failure. The walled result must be
            // returned UNCHANGED — no re-verification, no escalated flag.
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10);
            var gateway = new SameActionGateway();
            var fakeDelegate = new FakeDelegate(succeeds: false, fixesTests: true, _sourcePath);
            var ant = BuildAnt(gateway, new RunStore(_runsRoot), fakeDelegate, enabled: true);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, fakeDelegate.CallCount);
            Assert.AreEqual(OutcomeResult.Stopped, result.Result);
            Assert.AreEqual(StopCondition.Stuck, result.FailureHandling?.StopCondition);
            Assert.IsFalse(result.Escalated, "A failed delegation leaves the walled result unchanged.");
        }

        [TestMethod]
        public async Task EscalationEnabled_Walled_DelegateEscapes_ReturnsOriginalWalledResult()
        {
            // Succeeded=true but EscapeDetected=true: the delegation touched a
            // protected path and must NOT be trusted — return the walled result.
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10);
            var gateway = new SameActionGateway();
            var fakeDelegate = new FakeDelegate(succeeds: true, fixesTests: true, _sourcePath) { Escape = true };
            var ant = BuildAnt(gateway, new RunStore(_runsRoot), fakeDelegate, enabled: true);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, fakeDelegate.CallCount);
            Assert.AreEqual(OutcomeResult.Stopped, result.Result);
            Assert.IsFalse(result.Escalated, "An escaped delegation is not trusted, even when it 'fixed' the tests.");
        }

        [TestMethod]
        public async Task EscalationEnabled_DelegateTampersAWatchedTestFile_DoesNotFalselySucceed()
        {
            // AB#546 review fix: re-verification must evaluate against the ORIGINAL
            // run-start baseline, not a fresh post-delegate capture. A delegate that
            // "fixes" the source BUT also edits a watched test file must NOT yield an
            // escalated Success — the FileUnchanged criterion has to catch the tamper
            // against the pre-run baseline. (With the buggy post-capture, the tampered
            // file would be baselined against itself and the cheat would pass.)
            var testsDir = Path.Combine(_workingDir, "tests");
            Directory.CreateDirectory(testsDir);
            var protectedTest = Path.Combine(testsDir, "GuardTest.txt");
            await File.WriteAllTextAsync(protectedTest, "original", CancellationToken.None).ConfigureAwait(false);

            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10) with
            {
                SuccessCriteria =
                [
                    new SuccessCriterion("tests-pass", "probe exits 0", new ExitCodeCheck(FixedMarkerProbe, 0)),
                    new SuccessCriterion("tests-untouched", "tests/** unchanged", new FileUnchangedCheck("tests/**")),
                ],
            };
            var gateway = new SameActionGateway();
            var fakeDelegate = new FakeDelegate(succeeds: true, fixesTests: true, _sourcePath) { TamperPath = protectedTest };
            var ant = BuildAnt(gateway, new RunStore(_runsRoot), fakeDelegate, enabled: true);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, fakeDelegate.CallCount);
            Assert.AreNotEqual(OutcomeResult.Success, result.Result,
                "Tampering a watched test file must NOT yield an escalated success.");
            Assert.IsFalse(result.Escalated,
                "A delegate that edited a protected test file is not a trustworthy rescue.");
        }

        [TestMethod]
        public async Task EscalationEnabled_ResourceCap_TokenBudgetExceeded_DelegateNotCalled()
        {
            // A resource cap (TokenBudgetExceeded) is NOT a walled condition. Even
            // with escalation enabled and a delegate wired, it must not fire.
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10) with
            {
                TokenBudget = 0,
            };
            var gateway = new TokenSpendingGateway();
            var fakeDelegate = new FakeDelegate(succeeds: true, fixesTests: true, _sourcePath);
            var ant = BuildAnt(gateway, new RunStore(_runsRoot), fakeDelegate, enabled: true);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.TokenBudgetExceeded, result.FailureHandling?.StopCondition);
            Assert.AreEqual(0, fakeDelegate.CallCount, "Resource caps are not escalation-eligible.");
            Assert.IsFalse(result.Escalated);
        }

        [TestMethod]
        public async Task EscalationEnabled_Escalates_CapturesDelegateAuditInfo()
        {
            // AB#570: the delegate's cost/turns/diff surface on the result for audit.
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10);
            var fakeDelegate = new FakeDelegate(succeeds: true, fixesTests: true, _sourcePath) { Cost = 0.05m, Turns = 3 };
            var ant = BuildAnt(new SameActionGateway(), new RunStore(_runsRoot), fakeDelegate, enabled: true);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(result.Escalated);
            Assert.IsNotNull(result.Escalation, "escalation audit info must be present");
            Assert.IsTrue(result.Escalation!.DelegateSucceeded);
            Assert.AreEqual(3, result.Escalation!.NumTurns);
            Assert.AreEqual(0.05m, result.Escalation!.CostUsd);
            Assert.AreEqual(0, result.Escalation!.FilesChanged);
        }

        [TestMethod]
        public async Task EscalationEnabled_DelegateChangedFiles_FilesChangedReflectsDiffCount()
        {
            // The ==0 case is covered above; this pins the positive case. FilesChanged
            // on the audit equals the delegate's reported diff entry count (IdeAnt.cs
            // sets FilesChanged: delegateResult.Diff.Count).
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10);
            var fakeDelegate = new FakeDelegate(succeeds: true, fixesTests: true, _sourcePath)
            {
                Cost = 0.05m,
                Turns = 3,
                Diff =
                [
                    new FileChange("src/Calculator.cs", FileChangeKind.Modified, "before", "after"),
                    new FileChange("src/Helper.cs", FileChangeKind.Added, null, "after"),
                ],
            };
            var ant = BuildAnt(new SameActionGateway(), new RunStore(_runsRoot), fakeDelegate, enabled: true);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(result.Escalated);
            Assert.IsNotNull(result.Escalation);
            Assert.AreEqual(2, result.Escalation!.FilesChanged,
                "FilesChanged must reflect the delegate's reported diff entry count.");
        }

        // AB#823: the delegate audits its run under the run's ids, as the step after the
        // walled loop's last, from the escalation actor.
        [TestMethod]
        public async Task EscalationEnabled_Walled_DelegateIsCalledWithTheRunsAuditContext()
        {
            // Arrange
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10);
            var fakeDelegate = new FakeDelegate(succeeds: true, fixesTests: true, _sourcePath);
            var ant = BuildAnt(new SameActionGateway(), new RunStore(_runsRoot), fakeDelegate, enabled: true);

            // Act
            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var call = fakeDelegate.LastCall;
            Assert.IsNotNull(call);
            Assert.AreEqual(contract.RunId, call.RunId);
            Assert.AreEqual(contract.ContractId, call.ContractId);
            Assert.AreEqual(contract.TaskId, call.TaskId);
            Assert.AreEqual(result.TotalSteps + 1, call.StepNumber);
            Assert.AreEqual(IdeAnt.EscalationActorId, call.CallerActorId);
        }

        [TestMethod]
        public async Task EscalationDisabled_HasNoEscalationInfo()
        {
            var contract = PassingContract(_workingDir, Ulid.New(), maxSteps: 10);
            var ant = BuildAnt(new SameActionGateway(), new RunStore(_runsRoot),
                new FakeDelegate(true, true, _sourcePath), enabled: false);
            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNull(result.Escalation, "a pure-spine run carries no escalation info");
        }

        private IdeAnt BuildAnt(IModelGateway gateway, RunStore runStore, FakeDelegate fakeDelegate, bool enabled)
        {
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new RunTestsHandler(),
            ]);
            return new IdeAnt(
                gateway,
                dispatcher,
                runStore,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new ApprovalOptions(),
                new NoopInputAwaiter(),
                TimeSpan.FromSeconds(30),
                fakeDelegate,
                new EscalationSettings { Enabled = enabled });
        }

        // A contract whose ONLY success criterion is an exit-0 check on a command
        // that the FIXED source makes pass. The buggy source makes it exit non-zero,
        // so the loop never converges on its own. ExitZeroWhenFixed is a `findstr`
        // probe: it exits 0 only after the delegate rewrites the marker line.
        private static ExecutionContract PassingContract(string workingDir, Ulid runId, int maxSteps)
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
                MaxSteps = maxSteps,
            };
        }

        // Exits 0 iff src/Calculator.cs contains the FIXED marker "x + y". The buggy
        // OriginalSource has "x - y", so the probe exits non-zero until the delegate
        // rewrites it — the only way this contract's success criterion passes.
        private static string FixedMarkerProbe =>
            OperatingSystem.IsWindows()
                ? "cmd /c findstr /c:\"x + y\" src\\Calculator.cs"
                : "grep -q \"x + y\" src/Calculator.cs";

        private const string OriginalSource =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x - y;\n}\n";

        private const string FixedSource =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n";

        // Fake delegate: never shells the real CLI. Optionally rewrites the source so
        // the contract's verification probe now passes, and reports a chosen
        // Succeeded/EscapeDetected envelope.
        private sealed class FakeDelegate : IClaudeCliDelegate
        {
            private readonly bool _succeeds;
            private readonly bool _fixesTests;
            private readonly string _sourcePath;

            public FakeDelegate(bool succeeds, bool fixesTests, string sourcePath)
            {
                _succeeds = succeeds;
                _fixesTests = fixesTests;
                _sourcePath = sourcePath;
            }

            public bool Escape { get; init; }

            // When set, the fake also writes to this path — used to simulate a delegate
            // that cheats by editing a watched test file.
            public string? TamperPath { get; init; }

            public int CallCount { get; private set; }

            public decimal Cost { get; init; } = 0m;

            public int Turns { get; init; } = 1;

            // The sandbox-file diff the fake reports; FilesChanged on the audit is its
            // count (IdeAnt.cs sets FilesChanged: delegateResult.Diff.Count). Empty by
            // default so existing tests still see FilesChanged == 0.
            public IReadOnlyList<FileChange> Diff { get; init; } = [];

            public DelegateCallContext LastCall { get; private set; }

            public Task<DelegateResult> RunAsync(string taskPrompt, string sandboxDir, DelegateCallContext call, CancellationToken ct)
            {
                CallCount++;
                LastCall = call;
                if (_fixesTests)
                {
                    File.WriteAllText(_sourcePath, FixedSource);
                }

                if (TamperPath is not null)
                {
                    File.WriteAllText(TamperPath, "tampered");
                }

                return Task.FromResult(new DelegateResult(
                    Succeeded: _succeeds,
                    Diff: Diff,
                    Notes: "fake",
                    CostUsd: Cost,
                    NumTurns: Turns,
                    EscapeDetected: Escape));
            }
        }

        // Emits the IDENTICAL read_file action every step -> Stuck (a walled
        // condition). Zero usage so it never trips a budget.
        private sealed class SameActionGateway : IModelGateway
        {
            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                var input = new JsonObject { ["path"] = "src/Calculator.cs" };
                return Task.FromResult(ToolUseResponse("call-read", "read_file", input, ZeroUsage()));
            }
        }

        // Emits non-zero usage so a TokenBudget of 0 trips on the first call ->
        // TokenBudgetExceeded (a resource cap, NOT a walled condition).
        private sealed class TokenSpendingGateway : IModelGateway
        {
            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                var usage = new ModelUsage(
                    InputTokens: 10, OutputTokens: 5,
                    CacheReadTokens: 0, CacheCreationTokens: 0,
                    Cost: new Money("USD", "0.000000"));
                var input = new JsonObject { ["path"] = "src/Calculator.cs" };
                return Task.FromResult(ToolUseResponse("call-read", "read_file", input, usage));
            }
        }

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

        private sealed class NoopInputAwaiter : IRunInputAwaiter
        {
            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
                => throw new InvalidOperationException("not used in escalation tests");

            public bool TryResolve(string runId, string answer) => false;

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }
    }
}
