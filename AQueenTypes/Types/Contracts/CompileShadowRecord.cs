using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.Types.Contracts;

// ADR-0022 §9 shadow artifact (runs/<runId>/compile-shadow.json): what the compiler would
// have done for this run, next to the Plan contract that actually ran. A counterfactual, so
// it never goes on the ledger. Parity is true only for a compiled contract semantically
// identical to Plan's (ContractSemanticIdentity), false for any other would-be outcome, and
// null when the compiler produced no outcome. Only the exception TYPE is kept; the message
// can quote model output.
public sealed record CompileShadowRecord
{
    public const int CurrentSchemaVersion = 1;

    public const string FileName = "compile-shadow.json";

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public Ulid RunId { get; init; }

    public CompileShadowStatus Status { get; init; }

    public bool? Parity { get; init; }

    public IReadOnlyList<string> Differences { get; init; } = [];

    public IReadOnlyList<string> PlanCriteria { get; init; } = [];

    public IReadOnlyList<string> CompiledCriteria { get; init; }

    public IReadOnlyList<string> Questions { get; init; }

    public IReadOnlyList<AmbiguityTrigger> Triggers { get; init; }

    public CompileRefusalCode? RefusalCode { get; init; }

    public string RefusalDetail { get; init; }

    public string ErrorType { get; init; }

    public int ModelCalls { get; init; }

    public Money Cost { get; init; }

    public long DurationMs { get; init; }

    public int PinnedCriteria { get; init; }

    // The baseline-green probe (trigger 1) needs the run-start test baseline, which the Ant
    // captures after deliberation, so a shadow compile never has it.
    public bool BaselineCaptured { get; init; }
}
