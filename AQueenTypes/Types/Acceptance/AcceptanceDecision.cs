using System.Text.Json.Serialization;

namespace AQueen.Types.Acceptance;

// The Critic's verdict on one acceptance attempt. The only artifact allowed to
// move a task to 'accepted'. Invariants (enforced by AcceptanceDecisionFactory
// and AcceptanceDecisionValidator): (1) born-verified — 'accepted' is unreachable
// without gateL1.status == pass and evidence present; (2) deterministic — the L2
// judge only proposes a score, the verdict is issued by code against a threshold.
// Mirrors schemas/acceptance_decision.schema.json (AB#751). ledgerEventRef stays
// null until AB#754 hash-chains it into the durable ledger.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AcceptanceDecision(
    string DecisionId,
    string TaskId,
    string ContractRef,
    string EvidenceRef,
    AcceptanceVerdict Verdict,
    int Attempt,
    int MaxAttempts,
    GateL1Result GateL1,
    FalseCompletionGuard FalseCompletionGuard,
    DecidedBy DecidedBy,
    NextAction NextAction,
    DateTimeOffset CreatedAt,
    GateL2Result? GateL2 = null,
    string? LedgerEventRef = null,
    string SchemaVersion = "1.0");

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GateL1Result(
    GateStatus Status,
    int CriteriaTotal,
    int CriteriaPassed,
    DateTimeOffset RanAt,
    IReadOnlyList<GateL1Failure>? Failures = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GateL1Failure(
    string CriterionId,
    string Message,
    string? CheckRef = null,
    string? DetailRef = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GateL2Result(
    GateL2Status Status,
    double? Score,
    double Threshold,
    bool HoldoutApplied,
    DateTimeOffset RanAt,
    string? RubricRef = null,
    string? RationaleRef = null,
    IReadOnlyList<JudgeScore>? Judges = null,
    GateL2SkipReason? SkippedBy = null,
    IReadOnlyList<JudgedCriterionScore>? Criteria = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record JudgeScore(
    string JudgeId,
    double Score);

// ADR-0025 (AB#876): the judges' score for one prose-only criterion of a feature run, aggregated
// across judges the way the run score is. Met is derived by code (Score >= the gate's Threshold),
// never by the model. Null Criteria on the gate: the run had no judged criterion.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record JudgedCriterionScore(
    string CriterionId,
    double Score);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FalseCompletionGuard(
    bool EvidencePresent,
    bool BornVerified = true,
    bool RequiresVerification = true);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DecidedBy(
    string? PolicyVersion = null,
    string Component = "critic",
    bool DeterministicDecision = true);
