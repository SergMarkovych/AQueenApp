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
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Pass, verdict);
            Assert.AreEqual("Looks clean.", notes);
        }

        [TestMethod]
        [DataRow("pass", CriticVerdict.Pass)]
        [DataRow("concerns", CriticVerdict.Concerns)]
        [DataRow("fail", CriticVerdict.Fail)]
        public async Task ReviewAsync_ToolCall_AllVerdictValuesMapWhenFloorIsPass(string wireValue, CriticVerdict expected)
        {
            // Floor = Pass (Success + all criteria pass) so every wire verdict survives unchanged.
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: wireValue, notes: "n"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(expected, verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_NoToolCall_FreeTextJsonBody_ParsesAsFallback()
        {
            var gateway = new FakeModelGateway(_ => BuildTextResponse(
                "Here is my review:\n{\"verdict\":\"fail\",\"notes\":\"agent never edited the source\"}"));
            var critic = new Critic(gateway);

            var (verdict, notes) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Failure, AllFailCriteria(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Fail, verdict);
            Assert.AreEqual("agent never edited the source", notes);
        }

        [TestMethod]
        public async Task ReviewAsync_NoToolCall_NoParseableJson_ReturnsConcernsWithRawText()
        {
            var gateway = new FakeModelGateway(_ => BuildTextResponse(
                "I think the agent did okay but I'm not totally sure — the goal was vague."));
            var critic = new Critic(gateway);

            var (verdict, notes) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), CancellationToken.None)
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
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(seen);
            Assert.AreEqual(1, seen.Tools.Count);
            Assert.AreEqual("submit_verdict", seen.Tools[0].Name);
            Assert.AreEqual("critic", seen.CallerActorId);
        }

        // --- Mechanical floor / clamp tests --------------------------------

        [TestMethod]
        public void ComputeFloor_SuccessAndAllCriteriaPass_IsPass()
        {
            var floor = Critic.ComputeFloor(OutcomeResult.Success, AllPassCriteria());
            Assert.AreEqual(CriticVerdict.Pass, floor);
        }

        [TestMethod]
        public void ComputeFloor_AnyCriterionFails_IsFail()
        {
            var mixed = new[]
            {
                new CriterionResult("tests-pass", CriterionStatus.Pass),
                new CriterionResult("tests-untouched", CriterionStatus.Fail),
            };
            var floor = Critic.ComputeFloor(OutcomeResult.Success, mixed);
            Assert.AreEqual(CriticVerdict.Fail, floor);
        }

        [TestMethod]
        public void ComputeFloor_StoppedWithAllCriteriaPass_IsConcerns()
        {
            var floor = Critic.ComputeFloor(OutcomeResult.Stopped, AllPassCriteria());
            Assert.AreEqual(CriticVerdict.Concerns, floor);
        }

        [TestMethod]
        public void ComputeFloor_RunFailure_IsFailRegardlessOfCriteria()
        {
            var floor = Critic.ComputeFloor(OutcomeResult.Failure, AllPassCriteria());
            Assert.AreEqual(CriticVerdict.Fail, floor);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorFail_LLMSaysPass_ClampedToFail()
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: "pass", notes: "looks fine"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Failure, AllPassCriteria(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorConcerns_LLMSaysPass_ClampedToConcerns()
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: "pass", notes: "looks fine"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Stopped, AllPassCriteria(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorPass_LLMEscalatesToConcerns_PassedThrough()
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: "concerns", notes: "wandered before finding the bug"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        public async Task BuildReviewPrompt_IncludesPathArgsAndCriteriaResults_AndFloor()
        {
            // Regression for today's confabulation: the prior prompt omitted the path arg of
            // each action, so the Critic LLM could not tell that edit_file went to src/Calculator.cs
            // rather than the test file. Prove the prompt now carries the path + the mechanical
            // criteria results + the floor verdict.
            ModelRequest seen = null;
            var gateway = new FakeModelGateway(req => { seen = req; return BuildToolUseResponse("pass", "ok"); });
            var critic = new Critic(gateway);

            var ledger = new[] { EditFileLedgerEntry("src/Calculator.cs") };
            var criteria = AllPassCriteria();

            await critic
                .ReviewAsync(ContractWithCriteria(), ledger, OutcomeResult.Success, criteria, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(seen);
            var userText = ((TextBlock)seen.Messages[0].Content[0]).Text;
            StringAssert.Contains(userText, "path=src/Calculator.cs");
            StringAssert.Contains(userText, "tests-untouched: Pass");
            StringAssert.Contains(userText, "Mechanical floor verdict: Pass");
        }

        [TestMethod]
        public async Task ReviewAsync_FloorPass_LLMEscalatesToFail_PassedThrough()
        {
            // The clamp is upward-only: floor=Pass + LLM=Fail is allowed.
            // The enriched prompt (proved in BuildReviewPrompt_IncludesPathArgsAndCriteriaResults_AndFloor)
            // is the real defense against today's confabulation bug — the LLM is now given the path
            // args and mechanical criteria results it was missing. The clamp only stops the
            // inverse failure (LLM saying Pass when criteria already failed).
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(
                verdict: "fail",
                notes: "wandered before getting there"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(
                    ContractWithCriteria(),
                    new[] { EditFileLedgerEntry("src/Calculator.cs") },
                    OutcomeResult.Success,
                    AllPassCriteria(),
                    CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Fail, verdict);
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

        private static IReadOnlyList<CriterionResult> AllPassCriteria() =>
        [
            new CriterionResult("tests-pass", CriterionStatus.Pass),
            new CriterionResult("tests-untouched", CriterionStatus.Pass),
        ];

        private static IReadOnlyList<CriterionResult> AllFailCriteria() =>
        [
            new CriterionResult("tests-pass", CriterionStatus.Fail),
            new CriterionResult("tests-untouched", CriterionStatus.Pass),
        ];

        private static ExecutionContract ContractWithCriteria()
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
                SuccessCriteria:
                [
                    new SuccessCriterion("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0)),
                    new SuccessCriterion("tests-untouched", "no file under tests/ is modified", new FileUnchangedCheck("tests/**")),
                ],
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

        private static ExecutionLedgerEntry EditFileLedgerEntry(string path)
        {
            var empty = JsonDocument.Parse("{}").RootElement;
            var input = JsonDocument.Parse($"{{\"path\":\"{path}\",\"oldContent\":\"x - y\",\"newContent\":\"x + y\"}}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionLedgerEntry(
                EntryId: Ulid.New(),
                RunId: Ulid.New(),
                TaskId: Ulid.New(),
                ContractId: Ulid.New(),
                StepNumber: 4,
                ActorId: "ide-ant",
                ObservedState: new Observation("v1-ide-observation", empty),
                Interpretation: new Interpretation("(empty)", []),
                ChosenAction: new AgentAction(ActionKind.EditFile, input),
                RejectedActions: [],
                ExpectedResult: new Expectation("post-edit-tests", empty),
                ActualResult: new ActionResult(ActionResultStatus.Ok, empty, null, 0),
                VerificationResult: new Verification(VerificationStatus.Pass, "verification rule 'post-edit-tests': test command exit 0", []),
                Confidence: 1.0m,
                Usage: ZeroUsage(),
                StartedAt: now,
                FinishedAt: now);
        }
    }
}
