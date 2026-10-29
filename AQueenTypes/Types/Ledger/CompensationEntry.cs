using AQueen.Types.Ids;

namespace AQueen.Types.Ledger;

// AB#529 saga compensation: a durable before-image snapshot taken immediately
// before a side-effecting action mutates a file. On a failure trigger the run
// rolls back by replaying these entries in reverse. ExistedBefore false (with a
// null PriorContentBase64) means the file did not exist before the action
// (rollback deletes it); ExistedBefore true means PriorContentBase64 is the
// Base64 of the file's raw bytes, restored byte-for-byte so BOM, encoding and
// line endings survive the round-trip. Written to compensation.jsonl, one line
// per snapshot; file order is chronological. Mirrors ActivityJournalEntry —
// record only, no behavior.
//
// AB#867: CreatedDirectories lists the target's ancestor directories (working-dir
// relative, '/'-separated, deepest first) that did not exist when the snapshot was
// taken, so rollback can remove the ones the action created once they are empty.
// Null on entries written before it existed and when every ancestor existed.
public sealed record CompensationEntry(
    Ulid RunId,
    int StepNumber,
    string FilePath,
    string? PriorContentBase64,
    bool ExistedBefore,
    DateTimeOffset RecordedAt,
    IReadOnlyList<string>? CreatedDirectories = null);
