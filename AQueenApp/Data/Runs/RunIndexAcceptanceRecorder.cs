using AQueen.App.Engine.Persistence;
using AQueen.Types.Acceptance;
using AQueen.Types.Ids;

namespace AQueen.App.Data.Runs
{
    // AB#839: the engine's acceptance summary goes to the run row through the run index.
    // Stateless over the singleton index.
    public sealed class RunIndexAcceptanceRecorder(IRunIndex runIndex) : IRunAcceptanceRecorder
    {
        public void Record(Ulid runId, RunAcceptanceSummary summary)
        {
            ArgumentNullException.ThrowIfNull(summary);
            runIndex.RecordAcceptance(runId.Value, summary);
        }

        public void Clear(Ulid runId) => runIndex.RecordAcceptance(runId.Value, null);

        public RunAcceptanceSummary Recorded(Ulid runId) => runIndex.Get(runId.Value)?.Acceptance;

        public DateTimeOffset? RunCreatedAt(Ulid runId) => runIndex.Get(runId.Value)?.CreatedAt;
    }
}
