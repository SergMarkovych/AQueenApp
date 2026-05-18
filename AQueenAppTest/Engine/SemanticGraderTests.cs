using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Time;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class SemanticGraderTests
    {
        [TestMethod]
        public async Task GradeAsync_EmptyDiff_ReturnsNullWithoutCallingGateway()
        {
            var callCount = 0;
            var gateway = new FakeModelGateway(_ =>
            {
                callCount++;
                return BuildToolUseResponse(grade: "pass", notes: "n");
            });
            var grader = new SemanticGrader(gateway);

            var result = await grader
                .GradeAsync(MinimalContract(), EmptyDiff(), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNull(result, "Grader must skip the LLM call when diff is empty");
            Assert.AreEqual(0, callCount);
        }

        [TestMethod]
        public async Task GradeAsync_ToolCallSubmitGrade_ReturnsParsedGrade()
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(grade: "pass", notes: "Diff matches goal cleanly."));
            var grader = new SemanticGrader(gateway);

            var result = await grader
                .GradeAsync(MinimalContract(), OneFileDiff("src/Calculator.cs", "x - y", "x + y"), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(result);
            Assert.AreEqual(SemanticGrade.Pass, result.Value.Grade);
            Assert.AreEqual("Diff matches goal cleanly.", result.Value.Notes);
        }

        [TestMethod]
        public async Task GradeAsync_ToolCallConcerns_ReturnsConcerns()
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(grade: "concerns", notes: "src/Order.cs: alias method left behind"));
            var grader = new SemanticGrader(gateway);

            var result = await grader
                .GradeAsync(MinimalContract(), OneFileDiff("src/Order.cs", "old", "new"), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(result);
            Assert.AreEqual(SemanticGrade.Concerns, result.Value.Grade);
            StringAssert.Contains(result.Value.Notes, "src/Order.cs");
        }

        [TestMethod]
        public async Task GradeAsync_NoToolCall_FreeTextJsonBody_ParsesAsFallback()
        {
            var gateway = new FakeModelGateway(_ => BuildTextResponse(
                "Looking at the diff:\n{\"grade\":\"concerns\",\"notes\":\"src/X.cs adds alias, src/Y.cs still calls old name\"}"));
            var grader = new SemanticGrader(gateway);

            var result = await grader
                .GradeAsync(MinimalContract(), OneFileDiff("src/X.cs", "a", "b"), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(result);
            Assert.AreEqual(SemanticGrade.Concerns, result.Value.Grade);
            StringAssert.Contains(result.Value.Notes, "src/X.cs");
        }

        [TestMethod]
        public async Task GradeAsync_NoToolCall_NoParseableJson_ReturnsConcernsWithRawText()
        {
            var gateway = new FakeModelGateway(_ => BuildTextResponse("I'm not sure, the diff looks vague."));
            var grader = new SemanticGrader(gateway);

            var result = await grader
                .GradeAsync(MinimalContract(), OneFileDiff("src/X.cs", "a", "b"), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(result);
            Assert.AreEqual(SemanticGrade.Concerns, result.Value.Grade,
                "Unparseable response should default to Concerns (observational safety)");
            StringAssert.Contains(result.Value.Notes, "not parseable");
        }

        [TestMethod]
        public async Task GradeAsync_ToolReturnsUnknownGradeString_DefaultsToConcerns()
        {
            // Defensive: if a model emits a grade outside the enum, observational safety
            // says default to Concerns rather than silently coercing to Pass.
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(grade: "questionable", notes: "ambiguous"));
            var grader = new SemanticGrader(gateway);

            var result = await grader
                .GradeAsync(MinimalContract(), OneFileDiff("src/X.cs", "a", "b"), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(result);
            Assert.AreEqual(SemanticGrade.Concerns, result.Value.Grade);
        }

        [TestMethod]
        public async Task GradeAsync_ExplicitConcernsWithoutCitedPath_DemotedToPass()
        {
            // Anti-confabulation guard (AB#34): model returns explicit
            // grade=concerns but notes don't cite any path from the diff.
            // The parser demotes to Pass with explanatory note — Concerns
            // must be evidenced by a path citation, not just asserted.
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(
                grade: "concerns",
                notes: "something seems off but I can't put my finger on it"));
            var grader = new SemanticGrader(gateway);

            var result = await grader
                .GradeAsync(MinimalContract(), OneFileDiff("src/Calculator.cs", "x-y", "x+y"), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(result);
            Assert.AreEqual(SemanticGrade.Pass, result.Value.Grade,
                "Explicit concerns without a path citation must be demoted to Pass");
            StringAssert.Contains(result.Value.Notes, "demoted");
            StringAssert.Contains(result.Value.Notes, "something seems off",
                "Original grader notes must be preserved in the demotion message for audit");
        }

        [TestMethod]
        public async Task GradeAsync_ExplicitConcernsWithCitedPath_PreservesConcerns()
        {
            // Inverse of the demotion test: when notes DO cite a path from
            // the diff, Concerns is preserved as the grader returned it.
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(
                grade: "concerns",
                notes: "src/Order.cs: new Total() method aliases ComputeTotal but the Receipt call site is unchanged"));
            var grader = new SemanticGrader(gateway);

            var result = await grader
                .GradeAsync(MinimalContract(), OneFileDiff("src/Order.cs", "old", "new"), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(result);
            Assert.AreEqual(SemanticGrade.Concerns, result.Value.Grade);
            StringAssert.Contains(result.Value.Notes, "src/Order.cs");
        }

        [TestMethod]
        public async Task GradeAsync_FallbackTextWithEmbeddedConcernsJsonButNoCitedPath_PreservesAsSignal()
        {
            // AB#37: locks in the AB#36 design choice — text-fallback path
            // with embedded JSON grade=concerns is NOT subject to the
            // path-citation demotion rule, EVEN WHEN notes contain no path
            // from the diff. Rationale: the canonical path for an explicit
            // grade is the submit_grade tool call; if the model declined to
            // use it, the embedded JSON is treated as a "system can't tell"
            // signal, same as an unparseable response. Demoting would
            // suppress legitimate diagnostic signal.
            //
            // If the design intent changes (Option A in AB#36 — treat
            // text-fallback JSON as deliberate), flip the assertion to
            // SemanticGrade.Pass and verify the demotion note.
            var gateway = new FakeModelGateway(_ => BuildTextResponse(
                "I have some concerns: {\"grade\":\"concerns\",\"notes\":\"vague feelings, can't pinpoint\"}"));
            var grader = new SemanticGrader(gateway);

            var result = await grader
                .GradeAsync(MinimalContract(),
                            OneFileDiff("src/Calculator.cs", "x-y", "x+y"),
                            CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(result);
            Assert.AreEqual(SemanticGrade.Concerns, result.Value.Grade,
                "Text-fallback Concerns without path citation must be preserved as a diagnostic signal " +
                "(model declined the canonical tool call → treat as 'system can't tell').");
            StringAssert.Contains(result.Value.Notes, "vague feelings",
                "Original notes preserved (not demoted, no rewrite).");
        }

        [TestMethod]
        public void BuildGradePrompt_ContainsGoalAndBothBeforeAfterContent()
        {
            var contract = MinimalContractWithGoal("Rename ComputeTotal to Total");
            var diff = OneFileDiff("src/Order.cs", beforeContent: "int ComputeTotal()", afterContent: "int Total()");

            var prompt = SemanticGrader.BuildGradePrompt(contract, diff);

            StringAssert.Contains(prompt, "Rename ComputeTotal to Total");
            StringAssert.Contains(prompt, "src/Order.cs");
            StringAssert.Contains(prompt, "int ComputeTotal()");
            StringAssert.Contains(prompt, "int Total()");
            StringAssert.Contains(prompt, "BEFORE:");
            StringAssert.Contains(prompt, "AFTER:");
        }

        [TestMethod]
        public void BuildGradePrompt_TruncatedDiff_AnnouncesTruncation()
        {
            var diff = new DiffSnapshot(Ulid.New(), [
                new DiffEntry("src/A.cs", DiffStatus.Modified, "h1", "h2", "old", "new"),
            ], Truncated: true);

            var prompt = SemanticGrader.BuildGradePrompt(MinimalContract(), diff);

            StringAssert.Contains(prompt, "truncated");
        }

        private static ModelResponse BuildToolUseResponse(string grade, string notes)
        {
            var input = new JsonObject { ["grade"] = grade, ["notes"] = notes };
            return new ModelResponse(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content:
                [
                    new TextBlock("grading"),
                    new ToolUseBlock(
                        ToolCallId: "call-1",
                        Name: "submit_grade",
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
            Cost: new Money("USD", "0.000000"));

        private static DiffSnapshot EmptyDiff() => new(Ulid.New(), [], Truncated: false);

        private static DiffSnapshot OneFileDiff(string path, string beforeContent, string afterContent)
            => new(Ulid.New(),
                [new DiffEntry(path, DiffStatus.Modified, "h1", "h2", beforeContent, afterContent)],
                Truncated: false);

        private static ExecutionContract MinimalContract() => MinimalContractWithGoal("make the failing test pass");

        private static ExecutionContract MinimalContractWithGoal(string goal)
        {
            var emptyObj = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionContract(
                ContractId: Ulid.New(),
                RunId: Ulid.New(),
                TaskId: Ulid.New(),
                ParentContractId: null,
                Goal: goal,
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
                CostBudget: new Money("USD", "1.00"),
                AutonomyLevel: AutonomyLevel.Bounded,
                RuntimePolicyRef: "v1-default",
                TracePolicyRef: "v1-default",
                ModelProfileRef: "fake-model",
                CreatedAt: now,
                SealedAt: now,
                ExpiresAt: now.AddMinutes(1));
        }
    }
}
