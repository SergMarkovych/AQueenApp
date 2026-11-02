using AQueen.Types.Acceptance;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#839: keeps the run list's acceptance summary in step with the decision the run API
// serves. Record follows each write of a decision that changes it. AB#880: a write that may
// supersede one is preceded by recording the review verdict it would serve, not by Clear: an
// empty row is refilled from the run tree on start, which run code can write.
public interface IRunAcceptanceRecorder
{
    void Record(Ulid runId, RunAcceptanceSummary summary);

    void Clear(Ulid runId);

    // AB#847: the summary the run row holds now; null when none is recorded.
    RunAcceptanceSummary? Recorded(Ulid runId);

    // AB#888: the run row's CreatedAt, which decides whether a legacy ledger chain may be read
    // for the run (LedgerChainFormats); null when there is no row.
    DateTimeOffset? RunCreatedAt(Ulid runId);
}
