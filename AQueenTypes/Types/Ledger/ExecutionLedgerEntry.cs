using AQueen.Types.Ids;

namespace AQueen.Types.Ledger;

// Append-only; once written, never edited. stepNumber strictly increasing within a run.
// See docs/03-execution-truth.md §4.2 (invariants).
public sealed record ExecutionLedgerEntry(
    Ulid EntryId,
    Ulid RunId,
    Ulid TaskId,
    Ulid ContractId,
    int StepNumber,
    string ActorId,
    Observation ObservedState,
    Interpretation Interpretation,
    AgentAction ChosenAction,
    IReadOnlyList<RejectedAction> RejectedActions,
    Expectation ExpectedResult,
    ActionResult ActualResult,
    Verification VerificationResult,
    decimal Confidence,
    ModelUsage Usage,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt);
