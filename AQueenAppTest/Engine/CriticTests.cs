using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Time;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // Two paths to test: the primary submit_verdict tool-call path (what every
    // healthy provider should hit) and the text-JSON fallback (what survives
    // when a model ignores the tool and rambles).
    [TestClass]
    public class CriticTests
    {
        [TestMethod]
        public async Task ReviewAsync_ModelCallsSubmitVerdictTool_ReturnsParsedVerdict()
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: "pass", notes: "Looks clean."));
            var critic = new Critic(gateway);

            var (verdict, notes) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Pass, verdict);
            Assert.AreEqual("Looks clean.", notes);
        }

        [TestMethod]
        [DataRow("pass", CriticVerdict.Pass)]
        [DataRow("concerns", CriticVerdict.Concerns)]
        [DataRow("fail", CriticVerdict.Fail)]
        public async Task ReviewAsync_ToolCall_AllVerdictValuesMap(string wireValue, CriticVerdict expected)
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: wireValue, notes: "n"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(expected, verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_NoToolCall_FreeTextJsonBody_ParsesAsFallback()
        {
            // Model ignored the tool and answered in text. The JSON-in-text fallback should still work.
            var gateway = new FakeModelGateway(_ => BuildTextResponse(
                "Here is my review:\n{\"verdict\":\"fail\",\"notes\":\"agent never edited the source\"}"));
            var critic = new Critic(gateway);

            var (verdict, notes) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Fail, verdict);
            Assert.AreEqual("agent never edited the source", notes);
        }

        [TestMethod]
        public async Task ReviewAsync_NoToolCall_NoParseableJson_ReturnsConcernsWithRawText()
        {
            // The previous Ollama failure mode: thinking model returned only chain-of-thought,
            // no tool call and no JSON. We want a useful default — Concerns + the raw text.
            var gateway = new FakeModelGateway(_ => BuildTextResponse(
                "I think the agent did okay but I'm not totally sure — the goal was vague."));
            var critic = new Critic(gateway);

            var (verdict, notes) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Concerns, verdict);
            StringAssert.Contains(notes, "no submit_verdict tool call");
        }

        [TestMethod]
        public async Task ReviewAsync_SubmitVerdictToolIsAdvertised_InTheRequest()
        {
            ModelRequest seen = null;
            var gateway = new FakeModelGateway(req =>
            {
                seen = req;
                return BuildToolUseResponse("pass", "ok");
            });

            await new Critic(gateway)
                .ReviewAsync(MinimalContract(), MinimalLedger(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(seen);
            Assert.AreEqual(1, seen.Tools.Count);
            Assert.AreEqual("submit_verdict", seen.Tools[0].Name);
            Assert.AreEqual("critic", seen.CallerActorId);
        }

        private static ModelResponse BuildToolUseResponse(string verdict, string notes)
        {
            var input = new JsonObject { ["verdict"] = verdict, ["notes"] = notes };
            return new ModelResponse(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content:
                [
                    new TextBlock("reviewing run"),
                    new ToolUseBlock(
                        ToolCallId: "call-1",
                        Name: "submit_verdict",
                        Input: JsonSerializer.SerializeToElement(input)),
                ],
                StopReason: StopReason.ToolUse,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
        }

        private static ModelResponse BuildTextResponse(string text)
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
            Cost: new AQueen.Types.Money("USD", "0.000000"));

        private static ExecutionContract MinimalContract()
        {
            var emptyObj = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionContract(
                ContractId: Ulid.New(),
                RunId: Ulid.New(),
                TaskId: Ulid.New(),
                ParentContractId: null,
                Goal: "make the failing test pass",
                Environment: new EnvironmentSpec(EnvironmentKind.Ide, ".", "dotnet test"),
                SuccessCriteria: [],
                FailureConditions: [],
                VerificationRules: [],
                AllowedActions: [],
                ForbiddenActions: [],
                ObservationSchema: emptyObj,
                MaxSteps: 1,
                Timeout: new Duration(TimeSpan.FromMinutes(1)),
                TokenBudget: 1000,
                CostBudget: new AQueen.Types.Money("USD", "1.00"),
                AutonomyLevel: AutonomyLevel.Bounded,
                RuntimePolicyRef: "v1-default",
                TracePolicyRef: "v1-default",
                ModelProfileRef: "fake-model",
                CreatedAt: now,
                SealedAt: now,
                ExpiresAt: now.AddMinutes(1));
        }

        private static IReadOnlyList<ExecutionLedgerEntry> MinimalLedger()
        {
            var empty = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return
            [
                new ExecutionLedgerEntry(
                    EntryId: Ulid.New(),
                    RunId: Ulid.New(),
                    TaskId: Ulid.New(),
                    ContractId: Ulid.New(),
                    StepNumber: 1,
                    ActorId: "ide-ant",
                    ObservedState: new Observation("v1-ide-observation", empty),
                    Interpretation: new Interpretation("(empty)", []),
                    ChosenAction: new AgentAction(ActionKind.ReadFile, empty),
                    RejectedActions: [],
                    ExpectedResult: new Expectation("none", empty),
                    ActualResult: new ActionResult(ActionResultStatus.Ok, empty, null, 0),
                    VerificationResult: new Verification(VerificationStatus.Partial, "n/a", []),
                    Confidence: 1.0m,
                    Usage: ZeroUsage(),
                    StartedAt: now,
                    FinishedAt: now),
            ];
        }
    }
}
