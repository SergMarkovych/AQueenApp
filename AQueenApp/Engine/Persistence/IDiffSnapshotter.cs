using AQueen.Types;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Persistence;

// Computes a DiffSnapshot from an ExecutionLedger. Phase 1 of ADR-0009:
// the snapshot collects every edit_file / replace_in_file mutation per file (last-write-wins),
// classifies status (added/modified/deleted), and pairs each entry with
// before/after content hashes plus the raw new content as the "diff" string.
//
// Future phases may add a filesystem-walking implementation if mutations
// outside edit_file become possible. The interface stays stable; only the
// derivation method changes.
public interface IDiffSnapshotter
{
    DiffSnapshot Compute(Ulid runId, IReadOnlyList<ExecutionLedgerEntry> ledger);
}
