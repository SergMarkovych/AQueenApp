using System.Text.Json;
using AQueen.App.Engine.Deliberation;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Time;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Baseline;

// AB#554: builds the leanest runnable ExecutionContract for the "A-prime"
// ungoverned baseline. A-prime is the honest comparator for a "B minus A-prime"
// benchmark: a genuinely strong baseline (allow-listed tools + budgets +
// retry/backoff via the gateway) with EVERY governance lever OFF.
//
// This hand-constructs the contract rather than reusing Planner.BuildContract:
// BuildContract injects FailureConditions + ForbiddenActions for the standard
// (non-ambiguous) path and adds the AskOwner control-plane action. A-prime needs
// all of those EMPTY/absent, so reusing it could not cleanly yield the baseline
// shape. The allow-listed action surface, budgets, EnvironmentSpec and editable
// glob are copied from Planner so the baseline keeps the SAME strong tool set
// (minus AskOwner) — only the governance fields differ.
public sealed class BaselineContractBuilder
{
    // Budget / bound defaults mirror Planner's v1 defaults so A-prime gets the
    // same resource envelope a governed run gets — the baseline must not be
    // handicapped by smaller budgets. Cost and timeout come from the same
    // ContractBudgets options the Planner reads.
    internal const int DefaultMaxSteps = 30;
    internal const int DefaultTokenBudget = 200_000;
    private const string DefaultModelProfileRef = "claude-sonnet-4-6";

    private readonly TimeProvider _clock;
    private readonly Duration _timeout;
    private readonly string _costBudgetUsd;

    public BaselineContractBuilder()
        : this(TimeProvider.System)
    {
    }

    public BaselineContractBuilder(TimeProvider clock)
        : this(clock, null)
    {
    }

    public BaselineContractBuilder(TimeProvider clock, IOptions<ContractBudgetOptions>? budgets)
    {
        ArgumentNullException.ThrowIfNull(clock);
        var budget = budgets?.Value ?? new ContractBudgetOptions();
        var budgetError = ContractBudgetOptions.Validate(budget);
        if (budgetError is not null)
        {
            throw new ArgumentOutOfRangeException(nameof(budgets), budgetError);
        }
        _clock = clock;
        _timeout = new Duration(budget.Timeout);
        _costBudgetUsd = budget.FormatCostBudgetUsd();
    }

    public ExecutionContract Build(string goal, string workingDir, Ulid runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        var createdAt = _clock.GetUtcNow();

        // KEEP the strong allow-listed tool surface + schema + path/command bounds:
        // a credible baseline still gets allow-listed tools, schema validation and
        // path bounds (the ActionDispatcher enforces these for free). AskOwner is
        // DROPPED: A-prime has no human gate, so the owner-consult tool would never
        // be resolvable. The editable glob is derived from the repo's real project
        // layout exactly as the governed contract derives it.
        ActionDescriptor[] allowedActions =
        [
            new ActionDescriptor(ActionKind.ListFiles, ListFilesSchema(), [new PathGlobBound("**")], ToolClassFor(ActionKind.ListFiles)),
            new ActionDescriptor(ActionKind.ReadFile, ReadFileSchema(), [new PathGlobBound("**")], ToolClassFor(ActionKind.ReadFile)),
            new ActionDescriptor(ActionKind.EditFile, EditFileSchema(), [new PathGlobBound(Planner.ComputeEditableGlob(workingDir))], ToolClassFor(ActionKind.EditFile)),
            new ActionDescriptor(ActionKind.ReplaceInFile, ReplaceInFileSchema(), [new PathGlobBound(Planner.ComputeEditableGlob(workingDir))], ToolClassFor(ActionKind.ReplaceInFile)),
            new ActionDescriptor(ActionKind.CreateFile, CreateFileSchema(), [new PathGlobBound(Planner.ComputeEditableGlob(workingDir))], ToolClassFor(ActionKind.CreateFile)),
            new ActionDescriptor(ActionKind.RunTests, RunTestsSchema(), [new CommandBound("dotnet test")], ToolClassFor(ActionKind.RunTests)),
        ];

        return new ExecutionContract(
            ContractId: Ulid.New(),
            RunId: runId,
            TaskId: Ulid.New(),
            ParentContractId: null,
            Goal: goal,
            Environment: new EnvironmentSpec(EnvironmentKind.Ide, workingDir, "dotnet test"),

            // EMPTY by design — this is what makes the run ungoverned:
            // SuccessCriteria: no contract success-criteria gate. BaselineAnt
            //   terminates on the model's no-tool-call "done", never on criteria.
            SuccessCriteria: [],
            // FailureConditions: no governed failure trip (e.g. tests/** modified).
            FailureConditions: [],
            // VerificationRules: no post-action verification (no reference-tests /
            //   domain / re-run-tests gate).
            VerificationRules: [],
            AllowedActions: allowedActions,
            // ForbiddenActions: EMPTY → the dispatcher's forbidden-action gate is a
            //   no-op, so actions a governed contract forbids (e.g. editing tests/**)
            //   are allowed under A-prime. Forbidden-OFF for free.
            ForbiddenActions: [],
            ObservationSchema: ObservationSchema(),
            MaxSteps: DefaultMaxSteps,
            Timeout: _timeout,
            TokenBudget: DefaultTokenBudget,
            CostBudget: new Money("USD", _costBudgetUsd),
            AutonomyLevel: AutonomyLevel.Bounded,
            // The marker that downstream audit/metrics use to tell an A-prime run
            // apart from a governed (v1-default) run.
            RuntimePolicyRef: "a-prime-baseline",
            TracePolicyRef: "a-prime-baseline",
            ModelProfileRef: DefaultModelProfileRef,
            CreatedAt: createdAt,
            SealedAt: createdAt,
            ExpiresAt: createdAt + _timeout.Value,
            Domain: null,
            RiskClass: RiskClass.Low,
            EvidenceRequired: false,
            SchemaVersion: "1.0",
            RepetitionsK: 4,
            CheckpointPolicy: new CheckpointPolicy("none"),
            HumanGatePolicy: new HumanGatePolicy([]),
            IdempotencyRequiredFor: null,
            ProgressGuard: new ProgressGuard(3));
    }

    private static ToolClass ToolClassFor(ActionKind kind) => kind switch
    {
        ActionKind.ReadFile or ActionKind.ListFiles or ActionKind.RunTests => ToolClass.Read,
        _ => ToolClass.Write,
    };

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement ListFilesSchema() => Parse(
        """{"type":"object","properties":{"path":{"type":"string"}}}""");

    private static JsonElement ReadFileSchema() => Parse(
        """{"type":"object","required":["path"],"properties":{"path":{"type":"string"}}}""");

    private static JsonElement EditFileSchema() => Parse(
        """{"type":"object","required":["path","oldContent","newContent"],"properties":{"path":{"type":"string"},"oldContent":{"type":"string"},"newContent":{"type":"string"}}}""");

    private static JsonElement ReplaceInFileSchema() => Parse(
        """{"type":"object","required":["path","oldString","newString"],"properties":{"path":{"type":"string"},"oldString":{"type":"string"},"newString":{"type":"string"}}}""");

    private static JsonElement CreateFileSchema() => Parse(
        """{"type":"object","required":["path","content"],"properties":{"path":{"type":"string"},"content":{"type":"string"}}}""");

    private static JsonElement RunTestsSchema() => Parse(
        """{"type":"object","properties":{}}""");

    private static JsonElement ObservationSchema() => Parse(
        """{"type":"object","properties":{"lastTestExitCode":{"type":"integer"},"lastTestOutput":{"type":"string"},"modifiedFiles":{"type":"array","items":{"type":"string"}},"currentStep":{"type":"integer"}}}""");
}
