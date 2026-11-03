using AQueen.Messages;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;

namespace AQueen.App.Data.Runs
{
    // EF entity for the run index — the queryable record of every run. The
    // full Outcome is stored as a JSON column (OutcomeJson); the ExecutionLedger
    // itself stays on disk as JSONL (the hybrid-persistence decision).
    public class RunEntity
    {
        // ULID canonical form, 26 chars. Primary key.
        public string RunId { get; set; }

        public string Goal { get; set; }

        public string WorkingDir { get; set; }

        public RunStatus Status { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset? CompletedAt { get; set; }

        // Serialized AQueen.Types.Outcome, populated when the run finishes.
        public string OutcomeJson { get; set; }

        // Serialized AQueen.Types.Contracts.DomainContext (ADR-0011), set at
        // Register when the run selects a domain. Null for domain-agnostic runs.
        public string DomainJson { get; set; }

        // Set when background execution threw before producing an Outcome.
        public string Error { get; set; }

        // AB#555: which orchestrator executes this run, persisted as the enum
        // string. Nullable so rows created before the column existed read back as
        // null and map to RunMode.Governed.
        public RunMode? Mode { get; set; }

        // AB#744: the inbound Comms channel this run was started from, persisted at
        // Register so resume rebinds to it exactly instead of reverse-mapping
        // WorkingDir. Nullable so rows created before the column existed read back
        // as null and fall back to the WorkingDir reverse-map.
        public string ChannelId { get; set; }

        // AB#821: the project the run was started for. Null for runs started without
        // one and for rows created before the column existed.
        public string ProjectId { get; set; }

        // AB#836: where the run was started from, persisted as the enum string. Null
        // for rows created before the column existed.
        public RunSource? Source { get; set; }

        // ADR-0021 D3: set while the run is Paused, cleared when it resumes. The step and
        // question it paused on, when it paused and when the pause expires, and the
        // working-tree fingerprint a resume must still match. Null on every other run.
        public int? PausedStep { get; set; }

        public string PausedQuestion { get; set; }

        public DateTimeOffset? PausedAt { get; set; }

        public DateTimeOffset? PauseExpiresAt { get; set; }

        public string PauseFingerprint { get; set; }

        // ADR-0021 D3: when the run last went Paused -> Pending on the owner's answer. The
        // startup pass judges a Pending run's staleness from this, not from CreatedAt.
        public DateTimeOffset? ResumedAt { get; set; }

        // AB#839: the acceptance summary (RunAcceptanceSummary), set when the run's decision is
        // written; the verdict is stored as the enum string. Null on runs with no decision and
        // on rows created before the columns existed.
        public AcceptanceVerdict? Verdict { get; set; }

        public string VerdictReason { get; set; }

        public bool? EvidencePresent { get; set; }

        // AB#857: the client's Idempotency-Key (unique among the rows that have one) and the
        // run this one follows up on. Null on runs started without them and on older rows.
        public string IdempotencyKey { get; set; }

        public string FollowsRunId { get; set; }

        // ADR-0025: what the owner asked the run to do, persisted as the enum string. Null on rows
        // created before the column existed, which read back as FixBug.
        public TaskKind? Kind { get; set; }

        // ADR-0025 Ship: the owner's Keep or Discard of the finished run (enum string), the
        // task branch Keep created, the branch the folder was on before it, Keep's commit
        // and when the state was last set. Null until the owner ships, and on older rows.
        public ShipState? ShipState { get; set; }

        public string ShipBranch { get; set; }

        public string ShipBaseBranch { get; set; }

        public string ShipCommit { get; set; }

        public DateTimeOffset? ShippedAt { get; set; }

        // AB#882: how many times a host restart has resumed the run (an owner's answer to its
        // pause is not counted). Kept here, not in the run's folder, because run code can
        // write that folder; 0 on rows created before the column existed.
        public int ResumeCount { get; set; }

        // AB#824: why the run stopped or failed, persisted as the enum string. Null on runs that
        // have not ended and on rows created before the column existed (unknown).
        public RunStopReason? StopReason { get; set; }
    }
}
