using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#888: whether a run may be read in the legacy (pre-AB#888, run-independent) ledger chain
// format at all: only a run whose row was created before the host-recorded run-bound cutover.
// Decided from the database (row CreatedAt, cutover), never from a file in the run tree.
public interface ILegacyLedgerGate
{
    bool AllowsLegacy(Ulid runId);
}
