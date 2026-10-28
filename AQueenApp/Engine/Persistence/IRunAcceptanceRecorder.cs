using AQueen.Types.Acceptance;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#839: keeps the run list's acceptance summary in step with the decision the run API
// serves. Record follows each write of a decision that changes it; Clear precedes a write
// that may supersede one, so a crash in between leaves no summary (the list then reads the
// decision itself) rather than a stale one.
public interface IRunAcceptanceRecorder
{
    void Record(Ulid runId, RunAcceptanceSummary summary);

    void Clear(Ulid runId);

    // AB#847: the summary the run row holds now; null when none is recorded.
    RunAcceptanceSummary? Recorded(Ulid runId);
}
