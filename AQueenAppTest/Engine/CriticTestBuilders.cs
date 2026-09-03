using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Time;

namespace AQueen.Tests.Engine
{
    internal static class CriticTestBuilders
    {
        public static ModelResponse SubmitVerdictResponse(string verdict, string notes)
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

        public static ModelResponse SubmitAssessmentResponse(double score, string rationale)
        {
            var input = new JsonObject { ["score"] = score, ["rationale"] = rationale };
            return new ModelResponse(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content:
                [
                    new TextBlock("assessing run"),
                    new ToolUseBlock(
                        ToolCallId: "call-1",
                        Name: "submit_assessment",
                        Input: JsonSerializer.SerializeToElement(input)),
                ],
                StopReason: StopReason.ToolUse,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
        }

        public static ModelResponse TextResponse(string text)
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

        public static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));

        public static DiffSnapshot NoDiff() =>
            new(Ulid.New(), [], Truncated: false);

        public static DiffSnapshot ModifiedDiff(string path, string before, string after) =>
            new(Ulid.New(),
                [new DiffEntry(path, DiffStatus.Modified, "h-before", "h-after", before, after)],
                Truncated: false);

        public static ExecutionContract MinimalContract()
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
                CostBudget: new Money("USD", "1.00"),
                AutonomyLevel: AutonomyLevel.Bounded,
                RuntimePolicyRef: "v1-default",
                TracePolicyRef: "v1-default",
                ModelProfileRef: "fake-model",
                CreatedAt: now,
                SealedAt: now,
                ExpiresAt: now.AddMinutes(1));
        }

        public static IReadOnlyList<ExecutionLedgerEntry> MinimalLedger()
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

        public static AQueen.Types.Acceptance.EvidenceBundle EvidenceBundleFor(
            ExecutionContract contract, bool withDiffArtifact = true)
        {
            var artifacts = new List<AQueen.Types.Acceptance.ArtifactItem>();
            if (withDiffArtifact)
            {
                artifacts.Add(new AQueen.Types.Acceptance.ArtifactItem(
                    "patch.diff",
                    AQueen.Types.Acceptance.ArtifactKind.Diff,
                    AQueen.Types.Acceptance.AcceptanceRefs.ContentRef("int F() { return x + y; }"),
                    "text/x-diff"));
            }
            else
            {
                artifacts.Add(new AQueen.Types.Acceptance.ArtifactItem(
                    "no-file-changes",
                    AQueen.Types.Acceptance.ArtifactKind.Report,
                    AQueen.Types.Acceptance.AcceptanceRefs.ContentRef("none"),
                    "text/plain"));
            }

            return new AQueen.Types.Acceptance.EvidenceBundle(
                TaskId: contract.TaskId.Value,
                ContractRef: AQueen.Types.Acceptance.AcceptanceRefs.ContractRef(contract),
                ProducedBy: new AQueen.Types.Acceptance.Producer("ide-ant", contract.RunId.Value, "fake-model"),
                CreatedAt: DateTimeOffset.UtcNow,
                Artifacts: artifacts);
        }

        public static IReadOnlyList<CriterionResult> AllPassCriteria() =>
        [
            new CriterionResult("tests-pass", CriterionStatus.Pass),
            new CriterionResult("tests-untouched", CriterionStatus.Pass),
        ];

        public static IReadOnlyList<CriterionResult> AllFailCriteria() =>
        [
            new CriterionResult("tests-pass", CriterionStatus.Fail),
            new CriterionResult("tests-untouched", CriterionStatus.Pass),
        ];

        public static ExecutionContract ContractWithCriteria()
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
                CostBudget: new Money("USD", "1.00"),
                AutonomyLevel: AutonomyLevel.Bounded,
                RuntimePolicyRef: "v1-default",
                TracePolicyRef: "v1-default",
                ModelProfileRef: "fake-model",
                CreatedAt: now,
                SealedAt: now,
                ExpiresAt: now.AddMinutes(1));
        }

        public static ExecutionLedgerEntry EditFileLedgerEntry(string path)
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
