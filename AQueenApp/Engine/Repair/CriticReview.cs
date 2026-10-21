using AQueen.Types.Acceptance;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Repair;

// Result of the score-based Critic review (ADR-0015). Verdict is the pipeline
// CriticVerdict derived by the deterministic combine and consumed by Outcome;
// Score is the raw L2 judge proposal (recorded for audit), null when the lane skipped
// the judge (ADR-0023); Decision is the
// born-verified AcceptanceDecision persisted as the durable verification record.
public sealed record CriticReview(
    CriticVerdict Verdict,
    string Notes,
    double? Score,
    AcceptanceDecision Decision,
    IReadOnlyList<FloorCauseClass>? FloorCauseClasses = null);

// Acceptance-side inputs the Critic needs to assemble the AcceptanceDecision:
// the assembled Evidence Bundle (its ContractRef and content-hash feed the
// decision's refs), whether material evidence is present (born-verified guard),
// and the attempt/ceiling for the capping-to-review_queue rule. Attempt/MaxAttempts
// are single-pass placeholders in v1 (the multi-attempt acceptance loop is future
// work — AB#749/AB#750).
public sealed record AcceptanceInputs(
    EvidenceBundle Evidence,
    bool EvidencePresent,
    int Attempt,
    int MaxAttempts);
