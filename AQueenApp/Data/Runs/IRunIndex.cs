using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Data.Runs
{
    // Stop-reason strings persisted to a run's Error field by MarkStopped, shared
    // by the write site (RunExecutionService) and the resume read site
    // (RunResumptionService) so the resumable predicate cannot drift from the value
    // the executor records.
    public static class RunInterruption
    {
        // Host shutdown / hard kill: the run is resumable on next startup.
        public const string InterruptedReason = "Interrupted";

        // Owner /control stop: deliberate, not resumable.
        public const string StoppedReason = "Stopped";
    }

    // Mutable in-flight state of a single run. Outcome / Error are populated
    // when the run reaches a terminal state.
    public sealed class RunRecord
    {
        public required string RunId { get; init; }

        public required string Goal { get; init; }

        public required string WorkingDir { get; init; }

        public required DateTimeOffset CreatedAt { get; init; }

        public RunStatus Status { get; set; }

        public Outcome Outcome { get; set; }

        public string Error { get; set; }

        // AB#813: when the run reached a terminal state; null while Pending / Running.
        public DateTimeOffset? CompletedAt { get; set; }

        // ADR-0011: the domain selected for this run, threaded to the Planner.
        // Null for domain-agnostic runs.
        public DomainContext Domain { get; init; }

        // AB#555: which orchestrator executes this run. Defaults to Governed so
        // pre-existing rows (column added later) read back as the governed path.
        public RunMode Mode { get; init; }

        // AB#744: the inbound Comms channel the run was started from. Null for runs
        // not started via the inbox, and for pre-existing rows (column added later)
        // — resume falls back to reverse-mapping WorkingDir in those cases.
        public string ChannelId { get; init; }

        // AB#821: the project the run was started for; null when started without one.
        // Settable because archiving a project pins its folder-attributed runs to it.
        public string ProjectId { get; set; }
    }

    // The run index: a queryable record of every run and its status. Phase D
    // ships an in-memory implementation; Phase E swaps it for an EF-backed one
    // (the hybrid-persistence decision — EF for the index, JSONL for ledgers).
    public interface IRunIndex
    {
        // Creates a new run record (status Pending) with a freshly generated id.
        RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, RunMode mode = RunMode.Governed, string projectId = null);

        // Returns the record, or null if no run has that id.
        RunRecord Get(string runId);

        // All run records, most-recent-first.
        IReadOnlyList<RunRecord> GetAll();

        void MarkRunning(string runId);

        void Complete(string runId, Outcome outcome);

        void Fail(string runId, string error);

        // A run that was cancelled (owner /control stop or host shutdown) did not fail —
        // record it as Stopped, not Failed, so run history stays honest. reason is the
        // free-text cause (e.g. "Stopped" / "Interrupted").
        void MarkStopped(string runId, string reason);
    }
}
