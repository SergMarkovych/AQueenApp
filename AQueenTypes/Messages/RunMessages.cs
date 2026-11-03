using System.Text.Json.Serialization;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;

namespace AQueen.Messages
{
    // Lifecycle status of a run as seen over the HTTP surface. Adds Pending /
    // Running / Paused on top of the engine's terminal OutcomeResult states. The
    // attribute converter pins the wire form to snake_case regardless of the
    // (de)serializer's options, so the API and the typed Helper client agree.
    [JsonConverter(typeof(SnakeCaseLowerEnumConverter<RunStatus>))]
    public enum RunStatus
    {
        Pending,
        Running,
        Succeeded,
        Failed,
        Stopped,

        // ADR-0021 D3: the run timed out waiting for the owner's answer and has not
        // ended. It wrote no outcome; the owner's answer resumes it until the pause expires.
        Paused,
    }

    // 202 Accepted body for POST /api/runs.
    public class RunAcceptedMessage
    {
        public string RunId { get; set; }

        public RunStatus Status { get; set; }

        // AB#857: true when the request repeated an Idempotency-Key and this is the run the
        // first request started (Status is its current status). Omitted when false.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Replayed { get; set; }
    }

    // GET /api/runs/{runId} body. Outcome and Error are populated only once
    // the run reaches a terminal state.
    public class RunMessage
    {
        public string RunId { get; set; }

        public RunStatus Status { get; set; }

        public string Goal { get; set; }

        public string WorkingDir { get; set; }

        // AB#555: which path executed — Governed (full spine) or APrime
        // (scaffolded-ungoverned baseline). Lets run history tell them apart.
        public AQueen.Types.Enums.RunMode Mode { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        // AB#813: when the run reached a terminal state (Succeeded / Failed /
        // Stopped). Null while Pending / Running.
        public DateTimeOffset? CompletedAt { get; set; }

        // Set when the run finished (Succeeded / Failed / Stopped via the engine).
        public Outcome Outcome { get; set; }

        // AB#832: whether the run's outcome.json carries a signature that verifies under the
        // ledger key. False for a run recorded before AB#832, whose outcome is still served.
        // Set by GET /api/runs/{runId} only; null (omitted) when there is no outcome.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? OutcomeVerified { get; set; }

        // Set when the background execution itself threw before producing an Outcome.
        public string Error { get; set; }

        // AB#824: why the run stopped or failed (owner, a budget, timeout, host_restart, ...).
        // Null, and omitted from the wire, while the run has not ended, on an engine stop the
        // outcome's stop condition describes, and on runs recorded before the reason was stored.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RunStopReason? StopReason { get; set; }

        // AB#805: the question a Running run is parked on, awaiting the owner's
        // free-text answer (POST /api/runs/{runId}/answer). A Running run with a
        // PendingQuestion is "awaiting input" — deliberately not a RunStatus value,
        // since RunStatus is persisted. Null (and omitted from the wire) otherwise.
        // ADR-0021 D3: a Paused run carries the question it paused on here as well.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string PendingQuestion { get; set; }

        // ADR-0021 D3: when a Paused run's pause expires and the run stops. Null (and
        // omitted from the wire) unless the run is Paused.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? PauseExpiresAt { get; set; }

        // AB#821: the project the run belongs to — the one it was started for, or
        // else the project whose working directory it ran in. Null when neither.
        public string ProjectId { get; set; }

        public string ProjectName { get; set; }

        // AB#821: the pipeline stage a Pending / Running run is in (from its
        // progress.json). Null for terminal runs and before the first stage.
        public RunPhase? CurrentPhase { get; set; }

        // AB#836: where the run was started from (dashboard | telegram | api). Null, and
        // omitted from the wire, for runs recorded before the source was stored.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RunSource? Source { get; set; }

        // AB#836: the Telegram chat the run reports to. A run started for a project takes
        // the project's chat, so this alone does not mean "started from Telegram".
        // Null (omitted) when the run reports nowhere.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string ChannelId { get; set; }

        // AB#839: the acceptance verdict stored on the run when its decision was written, the
        // reason code (RunAcceptanceReasons) and whether evidence was present. Null, and
        // omitted from the wire, for a run with no decision or one recorded before AB#839;
        // GET /api/runs/{runId}/acceptance stays the full record.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AcceptanceVerdict? Verdict { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string VerdictReason { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? EvidencePresent { get; set; }

        // AB#857: the run this one follows up on (RunRequestDto.FollowsRunId). Null, and
        // omitted from the wire, for a run started on its own.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string FollowsRunId { get; set; }

        // ADR-0025: what the owner asked the run to do: fix-bug or add-feature.
        public TaskKind Kind { get; set; }

        // ADR-0025 Ship: Kept / Discarded, the task's branch and the branch the folder was on
        // before Keep, and when. All null (omitted) while the task is not kept yet.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ShipState? ShipState { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string ShipBranch { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string ShipBaseBranch { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? ShippedAt { get; set; }
    }
}
