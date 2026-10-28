using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;

namespace AQueen.Types;

// outcome.json is canon; outcome.md is a deterministic rendering of this record.
// See docs/03-execution-truth.md §7.
public sealed record Outcome(
    Ulid RunId,
    Ulid ContractId,
    Ulid TaskId,
    OutcomeResult Result,
    int TotalSteps,
    int TotalDurationMs,
    ModelUsage TotalUsage,
    IReadOnlyList<CriterionResult> SuccessCriteria,
    CriticVerdict CriticVerdict,
    string CriticNotes,
    FailureHandling? FailureHandling,
    SemanticGrade? SemanticGrade = null,
    string? SemanticGradeNotes = null,
    // AB#547: true when the run reached success only via the claude-cli escalation
    // delegate (AB#546). Default false. The bench/metrics segregate escalated runs so
    // they never count toward the pure-spine pass^k baseline.
    bool Escalated = false,
    // AB#570: durable audit of the escalation delegation (cost/turns/diff). Non-null
    // whenever escalation was attempted; null for a normal pure-spine run.
    EscalationInfo? Escalation = null,
    // Longest run of consecutive non-advancing steps (spec 08 §2), measured but never
    // enforced. Null (omitted from JSON) for runs that did not track it, including every
    // outcome.json written before the field existed.
    int? MaxNonAdvancingStreak = null,
    // The StopCondition a non-success run ended on before a ground-truth re-verify
    // promoted it to Success (IdeAnt terminal re-verify, or the Queen's reference-test
    // promotion). Null (omitted from JSON) when the run was not promoted, including
    // every outcome.json written before the field existed.
    StopCondition? PromotedFrom = null,
    // Spec 08 §4 claim-then-stall: for a non-success run, whether the agent's last turn
    // before the stop claimed completion (no tool call). Reported as its own metric and
    // never folded into false-completion. Null (omitted from JSON) for a successful run
    // and for every outcome.json written before the field existed.
    bool? ClaimedDoneBeforeStop = null,
    // The exception type that made an ARMED memory recall unavailable, i.e. the value that
    // lifted the Critic floor. Null (omitted from JSON) when recall was disarmed or worked,
    // and for every outcome.json written before the field existed.
    string? MemoryUnavailableReason = null,
    // The exception type of a failed post-verdict memory write. Recorded after the Critic
    // verdict and never changes it. Null (omitted from JSON) when the write succeeded or was
    // never attempted, and for every outcome.json written before the field existed.
    string? MemoryWriteFailure = null,
    // ADR-0023 Phase 1: Lane is the lane the run executed in (always Full in Phase 1);
    // ResolvedLane is the lane the risk policy selects, recorded in shadow; RiskFloorRules
    // lists the floor rules that fired. All null (omitted from JSON) on A-prime outcomes
    // and on every outcome.json written before the fields existed.
    GovernanceLane? Lane = null,
    GovernanceLane? ResolvedLane = null,
    RiskClass? EffectiveRiskClass = null,
    IReadOnlyList<RiskFloorRule>? RiskFloorRules = null,
    // AB#776 / ADR-0020: the distinct classes of the causes that held the Critic floor above
    // Pass, so over-rejection can be reported without infrastructure-tainted runs. Null
    // (omitted from JSON) for a clean floor and for every outcome.json written before the field.
    IReadOnlyList<FloorCauseClass>? FloorCauseClasses = null,
    // AB#715 Phase 3: always set on a governed outcome, isolated-attested on an attested host and
    // non-isolated on every other (AB#845), so a governed outcome without it was stripped. Null
    // (omitted) only on A-prime outcomes and on every outcome.json written before the field.
    RunIsolation? Isolation = null);
