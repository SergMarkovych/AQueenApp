using AQueen.Types.Ids;

namespace AQueen.Types.Ledger;

// Durable-Functions-style activity journal record. One per non-deterministic
// activity (model call, action dispatch, verify run). Written AFTER the
// activity's side-effect completes, so a journaled entry means the side-effect
// already landed. Separate from ledger.jsonl (the human-readable audit) —
// journal.jsonl is the replay cursor. Idempotency key = (RunId, StepNumber, Kind).
public sealed record ActivityJournalEntry(
    Ulid RunId,
    int StepNumber,
    string Kind,
    string ResultJson,
    DateTimeOffset RecordedAt);
