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
    DateTimeOffset FinishedAt,
    // AB#532: nullable + last so existing ledger.jsonl lines deserialize
    // unchanged (and a null value is omitted on write). Only steps where
    // Gate-1 ran carry a verdict.
    GateVerdict? Gate1Verdict = null,
    // AB#560: tamper-evident SHA-256 over the entry with this field excluded.
    // Stamped by the single writer; null on pre-AB#560 lines (unverifiable, not tampered).
    string? ContentHash = null);
