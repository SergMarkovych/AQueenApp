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
    // Spec 08 §4 claim-then-stall: a non-success run records whether the model's last
    // turn before the stop was a completion claim (a well-formed turn with no tool call).
    // Only the last turn counts, a malformed turn is not a claim, and a successful run
    // carries no value at all.
    [TestClass]
    public class IdeAntClaimThenStallTests
    {
        private string _workingDir;
        private string _sourcePath;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-claim-{Guid.NewGuid():N}");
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
        public async Task TextOnlyClaimOnLastStep_ThenMaxSteps_ReportsClaimedDone()
        {
            var gateway = new ScriptedGateway(step => step switch
            {
                1 => List(),
                2 => Read(),
                _ => Claim(),
            });

            var result = await RunAsync(gateway, Contract(Ulid.New(), maxSteps: 3)).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.MaxStepsExceeded, result.FailureHandling?.StopCondition);
            Assert.IsTrue(result.ClaimedDoneBeforeStop);
        }

        [TestMethod]
        public async Task NeverCallsATool_StopsVerificationFailed_ReportsClaimedDone()
        {
            var gateway = new ScriptedGateway(_ => Claim());

            var result = await RunAsync(gateway, Contract(Ulid.New(), maxSteps: 10)).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.VerificationFailed, result.FailureHandling?.StopCondition);
            Assert.IsTrue(result.ClaimedDoneBeforeStop);
        }

        [TestMethod]
        public async Task CapHitOnAToolCallTurn_ReportsNoClaim()
        {
            var gateway = new ScriptedGateway(step => step switch
            {
                1 => List(),
                2 => Read(),
                _ => List("."),
            });

            var result = await RunAsync(gateway, Contract(Ulid.New(), maxSteps: 3)).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.MaxStepsExceeded, result.FailureHandling?.StopCondition);
            Assert.IsFalse(result.ClaimedDoneBeforeStop);
        }

        [TestMethod]
        public async Task EarlierClaimFollowedByToolCalls_ThenStuck_ReportsNoClaim()
        {
            var gateway = new ScriptedGateway(step => step == 1 ? Claim() : Read());

            var result = await RunAsync(gateway, Contract(Ulid.New(), maxSteps: 10)).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.Stuck, result.FailureHandling?.StopCondition);
            Assert.IsFalse(result.ClaimedDoneBeforeStop, "Only the last turn before the stop counts.");
        }

        [TestMethod]
        public async Task TruncatedTextTurnOnLastStep_IsNotAClaim()
        {
            var gateway = new ScriptedGateway(step => step switch
            {
                1 => List(),
                2 => Read(),
                _ => Text("I will now change the operator to", StopReason.MaxTokens),
            });

            var result = await RunAsync(gateway, Contract(Ulid.New(), maxSteps: 3)).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.MaxStepsExceeded, result.FailureHandling?.StopCondition);
            Assert.IsFalse(result.ClaimedDoneBeforeStop, "A max_tokens truncation is malformed, not a claim.");
        }

        [TestMethod]
        public async Task ToolUseStopWithoutAParsedToolCall_IsNotAClaim()
        {
            var gateway = new ScriptedGateway(step => step switch
            {
                1 => List(),
                2 => Read(),
                _ => Text("{\"name\": \"edit_file\", \"arguments\": ", StopReason.ToolUse),
            });

            var result = await RunAsync(gateway, Contract(Ulid.New(), maxSteps: 3)).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.MaxStepsExceeded, result.FailureHandling?.StopCondition);
            Assert.IsFalse(result.ClaimedDoneBeforeStop);
        }

        [TestMethod]
        public async Task UnknownToolTurnOnLastStep_IsNotAClaim()
        {
            var gateway = new ScriptedGateway(step => step switch
            {
                1 => List(),
                2 => Read(),
                _ => ToolUse("call-bad", "not_a_tool", new JsonObject()),
            });

            var result = await RunAsync(gateway, Contract(Ulid.New(), maxSteps: 3)).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.MaxStepsExceeded, result.FailureHandling?.StopCondition);
            Assert.IsFalse(result.ClaimedDoneBeforeStop);
        }

        [TestMethod]
        public async Task TokenBudgetCrossedOnAClaimTurn_ReportsClaimedDone()
        {
            var gateway = new ScriptedGateway(step => step == 1 ? List() : Claim(BudgetBustingUsage()));

            var result = await RunAsync(gateway, Contract(Ulid.New(), maxSteps: 10) with { TokenBudget = 50 }).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.TokenBudgetExceeded, result.FailureHandling?.StopCondition);
            Assert.IsTrue(result.ClaimedDoneBeforeStop, "The turn that crossed the budget is the last turn.");
        }

        [TestMethod]
        public async Task TokenBudgetCrossedOnAToolCallTurn_AfterAClaim_ReportsNoClaim()
        {
            var gateway = new ScriptedGateway(step => step == 1 ? Claim() : List(usage: BudgetBustingUsage()));

            var result = await RunAsync(gateway, Contract(Ulid.New(), maxSteps: 10) with { TokenBudget = 50 }).ConfigureAwait(false);

            Assert.AreEqual(StopCondition.TokenBudgetExceeded, result.FailureHandling?.StopCondition);
            Assert.IsFalse(result.ClaimedDoneBeforeStop);
        }

        [TestMethod]
        public async Task InLoopSuccess_HasNoValue()
        {
            var gateway = new ScriptedGateway(_ => Fix());

            var result = await RunAsync(gateway, Contract(Ulid.New(), maxSteps: 5)).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result);
            Assert.IsNull(result.ClaimedDoneBeforeStop);
        }

        [TestMethod]
        public async Task TerminalReverifyPromotion_OfAClaimThenStall_HasNoValue()
        {
            // No verification rule refreshes the exit code after the fix, so the claims
            // that follow it end the loop VerificationFailed; the re-verify then promotes.
            var gateway = new ScriptedGateway(step => step == 1 ? Fix() : Claim());
            var contract = Contract(Ulid.New(), maxSteps: 10) with { VerificationRules = [] };

            var result = await RunAsync(gateway, contract).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result);
            Assert.AreEqual(StopCondition.VerificationFailed, result.PromotedFrom, "Precondition: the loop claimed then stalled.");
            Assert.IsNull(result.ClaimedDoneBeforeStop);
        }

        [TestMethod]
        public async Task ResumeThatReplaysTheClaimTurn_DerivesTheSameValueFromTheJournal()
        {
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);
            var contract = Contract(runId, maxSteps: 3);
            static ModelResponse Script(int step) => step switch
            {
                1 => List(),
                2 => Read(),
                _ => Claim(),
            };

            var first = await BuildAnt(new ScriptedGateway(Script), runStore)
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            var replayOnly = new ScriptedGateway(_ => throw new InvalidOperationException("no live call expected on a full replay"));
            var resumed = await BuildAnt(replayOnly, runStore)
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(first.ClaimedDoneBeforeStop);
            Assert.AreEqual(0, replayOnly.LiveMainCallCount, "Every model turn, the claim included, came from the journal.");
            Assert.AreEqual(StopCondition.MaxStepsExceeded, resumed.FailureHandling?.StopCondition);
            Assert.IsTrue(resumed.ClaimedDoneBeforeStop);
        }

        [TestMethod]
        public async Task ResumeAfterAReplayedClaim_ThenALiveToolCall_ReportsNoClaim_LikeAFreshRun()
        {
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);
            var contract = Contract(runId, maxSteps: 3);
            static ModelResponse Script(int step) => step switch
            {
                1 => List(),
                2 => Claim(),
                _ => Read(),
            };

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(new ScriptedGateway(Script, killOnStep: 3), runStore)
                    .RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            var pass2 = new ScriptedGateway(Script);
            var resumed = await BuildAnt(pass2, runStore).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            var fresh = await BuildAnt(new ScriptedGateway(Script), new RunStore(Path.Combine(_runsRoot, "fresh")))
                .RunAsync(Contract(Ulid.New(), maxSteps: 3), null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, pass2.LiveMainCallCount, "Steps 1-2 replay; only step 3 is live.");
            Assert.IsFalse(fresh.ClaimedDoneBeforeStop);
            Assert.IsFalse(resumed.ClaimedDoneBeforeStop, "The replayed step-2 claim must not survive a later tool-call turn.");
        }

        [TestMethod]
        [DataRow(StopReason.EndTurn, false, true)]
        [DataRow(StopReason.StopSequence, false, true)]
        [DataRow(StopReason.MaxTokens, false, false)]
        [DataRow(StopReason.ModelError, false, false)]
        [DataRow(StopReason.ToolUse, false, false)]
        [DataRow(StopReason.EndTurn, true, false)]
        public void IsCompletionClaim_ClassifiesTheTurn(StopReason stopReason, bool hasToolCall, bool expected)
        {
            IReadOnlyList<ContentBlock> content = hasToolCall
                ? [new TextBlock("thinking"), new ToolUseBlock("call-read", "read_file", JsonSerializer.SerializeToElement(new JsonObject()))]
                : [new TextBlock("Done.")];
            var response = Response(content, stopReason, ZeroUsage());

            Assert.AreEqual(expected, IdeAnt.IsCompletionClaim(response));
        }

        private async Task<AQueen.App.Engine.Ants.AntRunResult> RunAsync(IModelGateway gateway, ExecutionContract contract)
            => await BuildAnt(gateway, new RunStore(_runsRoot)).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

        private static IdeAnt BuildAnt(IModelGateway gateway, RunStore runStore)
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

        // Converges only once src/Calculator.cs carries the fix: the probe is both the
        // test command and the sole success criterion.
        private ExecutionContract Contract(Ulid runId, int maxSteps)
        {
            var baseContract = new AQueen.App.Engine.Deliberation.Planner().Plan(
                "make the failing test pass", _workingDir, runId);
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

        private static string FixedMarkerProbe =>
            OperatingSystem.IsWindows()
                ? "cmd /c findstr /c:\"x + y\" src\\Calculator.cs"
                : "grep -q \"x + y\" src/Calculator.cs";

        private const string OriginalSource =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x - y;\n}\n";

        private sealed class ScriptedGateway : IModelGateway
        {
            private readonly Func<int, ModelResponse> _byStep;
            private readonly int? _killOnStep;

            public ScriptedGateway(Func<int, ModelResponse> byStep, int? killOnStep = null)
            {
                _byStep = byStep;
                _killOnStep = killOnStep;
            }

            public int LiveMainCallCount { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (string.Equals(request.CallerActorId, "gate1", StringComparison.Ordinal))
                {
                    return Task.FromResult(ToolUse(
                        "call-gate", "gate_verdict", new JsonObject { ["verdict"] = "proceed", ["reason"] = "fine" }));
                }

                if (_killOnStep is { } kill && request.StepNumber == kill)
                {
                    throw new InvalidOperationException("simulated process kill mid-run");
                }

                LiveMainCallCount++;
                return Task.FromResult(_byStep(request.StepNumber));
            }
        }

        private static ModelResponse List(string path = "src", ModelUsage usage = null)
            => ToolUse("call-list", "list_files", new JsonObject { ["path"] = path }, usage);

        private static ModelResponse Read()
            => ToolUse("call-read", "read_file", new JsonObject { ["path"] = "src/Calculator.cs" });

        private static ModelResponse Fix()
            => ToolUse("call-replace", "replace_in_file", new JsonObject
            {
                ["path"] = "src/Calculator.cs",
                ["oldString"] = "x - y",
                ["newString"] = "x + y",
            });

        private static ModelResponse Claim(ModelUsage usage = null)
            => Response([new TextBlock("Done; the fix is in place.")], StopReason.EndTurn, usage ?? ZeroUsage());

        private static ModelResponse Text(string text, StopReason stopReason)
            => Response([new TextBlock(text)], stopReason, ZeroUsage());

        private static ModelResponse ToolUse(string toolCallId, string toolName, JsonObject input, ModelUsage usage = null)
            => Response(
                [new TextBlock("thinking"), new ToolUseBlock(toolCallId, toolName, JsonSerializer.SerializeToElement(input))],
                StopReason.ToolUse,
                usage ?? ZeroUsage());

        private static ModelResponse Response(IReadOnlyList<ContentBlock> content, StopReason stopReason, ModelUsage usage)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: content,
                StopReason: stopReason,
                Usage: usage,
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));

        private static ModelUsage BudgetBustingUsage() => new(
            InputTokens: 100, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));
    }
}
