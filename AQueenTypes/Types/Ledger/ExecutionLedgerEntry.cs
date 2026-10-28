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
    string? ContentHash = null,
    // AB#754: HMAC-SHA256 hash-chain over ledger entries. PrevHash links to the
    // previous entry's EntryHmac (a genesis seed for step 1); EntryHmac = HMAC(key,
    // PrevHash || canonicalJson(entry with both chain fields excluded)). Nullable +
    // last so pre-AB#754 lines deserialize unchanged and are read as legacy/unchained
    // (not tampered). The key is never stored here — it comes from ISecretProvider.
    string? PrevHash = null,
    string? EntryHmac = null,
    // AB#849: the run journal's head (seq and mac of its last line) when this entry was
    // appended. Inside the signed payload, so a resume can require the journal to still hold
    // that line: a journal cut back below it is untrusted. Null when no journal line existed,
    // and on entries written before AB#849 (their runs' journals are unsigned, so untrusted).
    long? JournalSeq = null,
    string? JournalMac = null);
