using AQueen.Types.Ids;

namespace AQueen.Types;

// Per-run file-change snapshot consumed by the SemanticGrader role (ADR-0009).
// Phase 1 derives this from the ExecutionLedger's edit_file, replace_in_file and
// create_file actions — last write wins per path. Future phases may switch to a filesystem
// snapshot if mutations the ledger cannot reconstruct enter the engine.
//
// Stored at runs/<runId>/diff.json alongside outcome.json.
public sealed record DiffSnapshot(
    Ulid RunId,
    IReadOnlyList<DiffEntry> Entries,
    bool Truncated);

public sealed record DiffEntry(
    string Path,
    DiffStatus Status,
    string BeforeHash,
    string AfterHash,
    string BeforeContent,
    string AfterContent);

public enum DiffStatus
{
    Added,
    Modified,
    Deleted,
}
