using AQueen.App.Engine.Persistence;
using AQueen.Types.Acceptance;
using AQueen.Types.Ids;

namespace AQueen.Tests.TestBase
{
    // AB#839: records what the Queen and the Light-lane auditor tell the run list, in order.
    internal sealed class RecordingAcceptanceRecorder : IRunAcceptanceRecorder
    {
        public const string Record = "record";

        public const string Clear = "clear";

        public List<(string Op, Ulid RunId, RunAcceptanceSummary Summary)> Calls { get; } = [];

        void IRunAcceptanceRecorder.Record(Ulid runId, RunAcceptanceSummary summary) => Calls.Add((Record, runId, summary));

        void IRunAcceptanceRecorder.Clear(Ulid runId) => Calls.Add((Clear, runId, null));

        RunAcceptanceSummary IRunAcceptanceRecorder.Recorded(Ulid runId)
            => Calls.LastOrDefault(c => c.RunId == runId).Summary;

        // No run row: a legacy ledger chain is never read for these runs (AB#888).
        DateTimeOffset? IRunAcceptanceRecorder.RunCreatedAt(Ulid runId) => null;
    }
}
