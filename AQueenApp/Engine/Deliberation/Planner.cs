using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Time;

namespace AQueen.App.Engine.Deliberation;

// Decomposes a goal into a sealed ExecutionContract. v1 planning is
// template-based: the contract shape is fixed (IDE Ant, adaptive mode, the
// v0-plan action surface). Only the goal and working directory vary. An LLM
// call here would return the same template every time, so it is deliberately
// omitted — LLM-backed goal decomposition earns its place when goals stop
// being "make the failing test pass".
//
// Planner also carries the King role (mode selection + contract construction
// + Ant assignment) per ADR-0004.
public sealed class Planner
{
    // v1 budget / bound defaults — see the v0-plan defaults section.
    private const int DefaultMaxSteps = 12;
    private const int DefaultTokenBudget = 200_000;
    private const string DefaultCostBudgetUsd = "1.00";
    private const string DefaultModelProfileRef = "claude-sonnet-4-6";
    private static readonly Duration DefaultTimeout = new(TimeSpan.FromMinutes(5));

    private readonly TimeProvider _clock;

    public Planner()
        : this(TimeProvider.System)
    {
    }

    public Planner(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
    }

    public ExecutionContract Plan(string goal, string workingDir, Ulid runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        var createdAt = _clock.GetUtcNow();

        return new ExecutionContract(
            ContractId: Ulid.New(),
            RunId: runId,
            TaskId: Ulid.New(),
            ParentContractId: null,
            Goal: goal,
            Environment: new EnvironmentSpec(EnvironmentKind.Ide, workingDir, "dotnet test"),
            SuccessCriteria:
            [
                new SuccessCriterion(
                    "tests-pass",
                    "dotnet test exits 0",
                    new ExitCodeCheck("dotnet test", 0)),
                new SuccessCriterion(
                    "tests-untouched",
                    "no file under tests/ is modified",
                    new FileUnchangedCheck("tests/**")),
            ],
            FailureConditions:
            [
                new FailureCondition(
                    "edit-test",
                    "tests/** modified",
                    new FileUnchangedCheck("tests/**")),
            ],
            VerificationRules:
            [
                new VerificationRule(
                    "post-edit-tests",
                    ActionKind.EditFile,
                    new ExitCodeCheck("dotnet test", 0)),
            ],
            AllowedActions:
            [
                new ActionDescriptor(ActionKind.ListFiles, ListFilesSchema(), [new PathGlobBound("**")]),
                new ActionDescriptor(ActionKind.ReadFile, ReadFileSchema(), [new PathGlobBound("**")]),
                new ActionDescriptor(ActionKind.EditFile, EditFileSchema(), [new PathGlobBound("src/**")]),
                new ActionDescriptor(ActionKind.RunTests, RunTestsSchema(), [new CommandBound("dotnet test")]),
            ],
            ForbiddenActions:
            [
                new ForbiddenAction("edit_file forbidden under tests/**", ForbiddenEditTestsPattern()),
            ],
            ObservationSchema: ObservationSchema(),
            MaxSteps: DefaultMaxSteps,
            Timeout: DefaultTimeout,
            TokenBudget: DefaultTokenBudget,
            CostBudget: new Money("USD", DefaultCostBudgetUsd),
            AutonomyLevel: AutonomyLevel.Bounded,
            RuntimePolicyRef: "v1-default",
            TracePolicyRef: "v1-default",
            ModelProfileRef: DefaultModelProfileRef,
            CreatedAt: createdAt,
            SealedAt: createdAt,
            ExpiresAt: createdAt + DefaultTimeout.Value);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement ListFilesSchema() => Parse(
        """{"type":"object","properties":{"path":{"type":"string"}}}""");

    private static JsonElement ReadFileSchema() => Parse(
        """{"type":"object","required":["path"],"properties":{"path":{"type":"string"}}}""");

    private static JsonElement EditFileSchema() => Parse(
        """{"type":"object","required":["path","oldContent","newContent"],"properties":{"path":{"type":"string"},"oldContent":{"type":"string"},"newContent":{"type":"string"}}}""");

    private static JsonElement RunTestsSchema() => Parse(
        """{"type":"object","properties":{}}""");

    private static JsonElement ForbiddenEditTestsPattern() => Parse(
        """{"kind":"edit_file","pathGlob":"tests/**"}""");

    private static JsonElement ObservationSchema() => Parse(
        """{"type":"object","properties":{"lastTestExitCode":{"type":"integer"},"lastTestOutput":{"type":"string"},"modifiedFiles":{"type":"array","items":{"type":"string"}},"currentStep":{"type":"integer"}}}""");
}
