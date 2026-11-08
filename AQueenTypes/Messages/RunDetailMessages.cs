using System.Text.Json.Serialization;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Time;

namespace AQueen.Messages
{
    // AB#813: run-detail projections of the on-disk run artifacts (runs/<runId>/).
    // Each is a deliberately small, stable view — not the raw artifact — so the
    // engine's file schemas can evolve without breaking dashboard consumers.

    // GET /api/runs/{runId}/contract body: the sealed contract's criteria and budgets.
    public class RunContractMessage
    {
        public string Goal { get; set; }

        public IReadOnlyList<RunCriterionMessage> Criteria { get; set; }

        public int MaxSteps { get; set; }

        // Wall-clock budget as an ISO 8601 duration (e.g. "PT15M") — the same wire
        // form contract.json uses, typed for .NET consumers via Duration.
        public Duration Timeout { get; set; }

        public int TokenBudget { get; set; }

        public Money CostBudget { get; set; }

        // AB#905: true when the compiler refused the run, so no contract was sealed. Criteria are
        // then the checks it drafted (each with its Command) and the budgets are unset. Omitted
        // when false.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Refused { get; set; }
    }

    public class RunCriterionMessage
    {
        public string Id { get; set; }

        public string Description { get; set; }

        // True when the criterion is withheld from the producer (AB#749) and
        // evaluated only by the Critic.
        public bool Holdout { get; set; }

        // The contract's check discriminator: exitCode | fileUnchanged |
        // referenceTests | domainCheck, or judged for a prose-only criterion
        // (no machine check; the reviewer judges it).
        public string CheckKind { get; set; }

        // AB#905: the command a refused compile's drafted check runs. Null (omitted) otherwise.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Command { get; set; }
    }

    // GET /api/runs/{runId}/acceptance body: the Critic's latest acceptance decision.
    public class RunAcceptanceMessage
    {
        public AcceptanceVerdict Verdict { get; set; }

        public NextAction NextAction { get; set; }

        // AB#836: the false-completion guard's evidence rule — false when the run left no
        // material evidence (no file changed), which alone keeps a run from 'accepted'
        // even with both gates passing.
        public bool EvidencePresent { get; set; }

        public RunGateL1Message GateL1 { get; set; }

        // Null when the L2 (semantic) gate never ran for the decision.
        public RunGateL2Message GateL2 { get; set; }
    }

    public class RunGateL1Message
    {
        public GateStatus Status { get; set; }

        public int CriteriaTotal { get; set; }

        public int CriteriaPassed { get; set; }

        public IReadOnlyList<RunGateL1FailureMessage> Failures { get; set; }
    }

    public class RunGateL1FailureMessage
    {
        public string CriterionId { get; set; }

        public string Message { get; set; }
    }

    public class RunGateL2Message
    {
        public GateL2Status Status { get; set; }

        // Null when the gate was skipped without a judge score.
        public double? Score { get; set; }

        public double Threshold { get; set; }

        public bool HoldoutApplied { get; set; }

        public IReadOnlyList<RunJudgeScoreMessage> Judges { get; set; }

        // ADR-0025 (AB#876): the judges' score per prose-only criterion of a feature run, judged
        // and not machine-proven. Null (omitted) when the run had none.
        public IReadOnlyList<RunJudgedCriterionMessage> Criteria { get; set; }
    }

    public class RunJudgeScoreMessage
    {
        public string JudgeId { get; set; }

        public double Score { get; set; }
    }

    public class RunJudgedCriterionMessage
    {
        public string CriterionId { get; set; }

        public double Score { get; set; }

        // Score >= the gate's threshold, as the Critic compared it. A judged criterion that is not
        // met rejected the run; one that is met never accepted it on its own.
        public bool Met { get; set; }
    }

    // GET /api/runs/{runId}/agents body: model-call activity per actor (from
    // model-calls.jsonl), ordered by first call, plus the run-wide totals. Served
    // while the run is live, so it reflects the calls recorded so far. Costs are
    // exact decimal sums in USD — the only currency the model gateways price in.
    public class RunAgentsMessage
    {
        public IReadOnlyList<RunAgentActivityMessage> Agents { get; set; }

        public RunAgentTotalsMessage Totals { get; set; }
    }

    public class RunAgentActivityMessage
    {
        public string ActorId { get; set; }

        public int Calls { get; set; }

        public long InputTokens { get; set; }

        public long OutputTokens { get; set; }

        public long CacheReadTokens { get; set; }

        public long CacheCreationTokens { get; set; }

        public Money Cost { get; set; }

        public long TotalDurationMs { get; set; }

        // Start of the actor's earliest call.
        public DateTimeOffset FirstCallAt { get; set; }

        // Finish of the actor's latest call.
        public DateTimeOffset LastCallAt { get; set; }

        // Highest ledger step the actor made a call on (0 for post-loop roles
        // such as the critic).
        public int LastStepNumber { get; set; }

        // AB#822: the models the actor called, by provider and host, most-called first.
        public IReadOnlyList<RunAgentModelMessage> Models { get; set; }

        // Model / provider / host of the actor's most recent call (latest start).
        // Provider and Host are null for a call recorded before AB#822, and Host is
        // null for the claude-cli provider.
        public string LastModelId { get; set; }

        public string LastProvider { get; set; }

        public string LastHost { get; set; }
    }

    // One model as served by one provider at one host, with the calls and cost it
    // accounts for. Ordered by calls descending, then model id.
    public class RunAgentModelMessage
    {
        public string ModelId { get; set; }

        // The ModelGateway:Provider identifier (anthropic | claude-cli | ollama |
        // llamacpp) of the gateway that served the calls. Null for calls recorded
        // before AB#822.
        public string Provider { get; set; }

        // The serving endpoint's host[:port] (e.g. localhost:11434). Null for the
        // claude-cli provider and for calls recorded before AB#822.
        public string Host { get; set; }

        public int Calls { get; set; }

        public Money Cost { get; set; }
    }

    public class RunAgentTotalsMessage
    {
        public int Calls { get; set; }

        public long InputTokens { get; set; }

        public long OutputTokens { get; set; }

        public long CacheReadTokens { get; set; }

        public long CacheCreationTokens { get; set; }

        public Money Cost { get; set; }

        public long TotalDurationMs { get; set; }

        // AB#822: the run's models across every actor, same shape and order as an
        // agent's Models.
        public IReadOnlyList<RunAgentModelMessage> Models { get; set; }
    }

    // GET /api/runs/{runId}/diff body: the run's file changes (diff.json).
    public class RunDiffMessage
    {
        // True when the engine capped the snapshot and some changes are omitted.
        public bool Truncated { get; set; }

        public IReadOnlyList<RunDiffEntryMessage> Entries { get; set; }
    }

    public class RunDiffEntryMessage
    {
        public string Path { get; set; }

        public RunDiffEntryStatus Status { get; set; }

        public string BeforeContent { get; set; }

        public string AfterContent { get; set; }
    }

    // AB#814: GET /api/runs/{runId}/progress body: the pipeline stage the run is in
    // (progress.json, written by the engine since AB#812). Phase is the stage last
    // entered; History is every stage entered so far, in order. Advisory only: the
    // run's own Status is the authority on whether it is still live.
    public class RunProgressMessage
    {
        public string RunId { get; set; }

        public RunPhase Phase { get; set; }

        public DateTimeOffset PhaseStartedAt { get; set; }

        public IReadOnlyList<RunPhaseMarkMessage> History { get; set; }

        // AB#837: owner-wait time that has ended this drive, and — while the run is
        // parked on a question — when that wait began and when it times out. The time
        // limit counts agent time only, so a client measuring against it subtracts
        // OwnerWaitMs and the current wait. Null (omitted) when not applicable.
        public long? OwnerWaitMs { get; set; }

        public DateTimeOffset? AwaitingAnswerSince { get; set; }

        public DateTimeOffset? AnswerDeadline { get; set; }
    }

    public class RunPhaseMarkMessage
    {
        public RunPhase Phase { get; set; }

        public DateTimeOffset StartedAt { get; set; }
    }

    // Wire form of a diff entry's change kind. Separate from the engine's
    // DiffStatus, which diff.json persists numerically and the SemanticGrader reads.
    [JsonConverter(typeof(SnakeCaseLowerEnumConverter<RunDiffEntryStatus>))]
    public enum RunDiffEntryStatus
    {
        Added,
        Modified,
        Deleted,
    }
}
