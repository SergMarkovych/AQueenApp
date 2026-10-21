namespace AQueen.Types.Acceptance;

// Born-verified enforcement in code (defense-in-depth alongside strict deserialize).
// The verdict is DERIVED here from the gate results, not accepted as an input, so it
// is structurally impossible to emit 'accepted' without a passing L1, a passing L2
// (when present), and evidence. Consistency between verdict and nextAction is also
// derived. Mirrors the reference critic.py decide/_emit combine (AB#751) and the
// ContractValidator return idiom for the paired AcceptanceDecisionValidator.
public static class AcceptanceDecisionFactory
{
    public static AcceptanceDecision Create(
        string decisionId,
        string taskId,
        string contractRef,
        string evidenceRef,
        GateL1Result gateL1,
        GateL2Result? gateL2,
        bool evidencePresent,
        bool requiresVerification,
        int attempt,
        int maxAttempts,
        string policyVersion,
        DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrEmpty(decisionId);
        ArgumentException.ThrowIfNullOrEmpty(taskId);
        ArgumentException.ThrowIfNullOrEmpty(contractRef);
        ArgumentException.ThrowIfNullOrEmpty(evidenceRef);
        ArgumentNullException.ThrowIfNull(gateL1);

        var l1Pass = gateL1.Status == GateStatus.Pass;
        var l2Pass = gateL2 is null || gateL2.Status == GateL2Status.Pass || IsSkippedByLane(gateL2);
        var accepted = evidencePresent && l1Pass && l2Pass;

        var verdict = accepted ? AcceptanceVerdict.Accepted : AcceptanceVerdict.Rejected;
        if (verdict == AcceptanceVerdict.Rejected && attempt >= maxAttempts)
        {
            verdict = AcceptanceVerdict.ReviewQueue;
        }

        var nextAction = verdict switch
        {
            AcceptanceVerdict.Accepted => NextAction.EmitCompleted,
            AcceptanceVerdict.ReviewQueue => NextAction.EscalateHuman,
            _ => NextAction.ReturnToProducer,
        };

        return new AcceptanceDecision(
            DecisionId: decisionId,
            TaskId: taskId,
            ContractRef: contractRef,
            EvidenceRef: evidenceRef,
            Verdict: verdict,
            Attempt: attempt,
            MaxAttempts: maxAttempts,
            GateL1: gateL1,
            FalseCompletionGuard: new FalseCompletionGuard(
                EvidencePresent: evidencePresent,
                RequiresVerification: requiresVerification),
            DecidedBy: new DecidedBy(PolicyVersion: policyVersion),
            NextAction: nextAction,
            CreatedAt: createdAt,
            GateL2: gateL2);
    }

    // ADR-0023 D4: the Light lane's explicit L2 record. Status is Skipped (never Pass) and
    // carries no score, so the record can never show a judge pass that did not happen.
    public static GateL2Result SkippedByLane(double threshold, bool holdoutApplied, DateTimeOffset ranAt)
        => new(
            Status: GateL2Status.Skipped,
            Score: null,
            Threshold: threshold,
            HoldoutApplied: holdoutApplied,
            RanAt: ranAt,
            SkippedBy: GateL2SkipReason.Lane);

    // A skip counts as non-blocking only when it is the lane's explicit skip; a Skipped
    // status without that reason (or with a score) is not an L2 pass and rejects.
    public static bool IsSkippedByLane(GateL2Result? gateL2)
        => gateL2 is { Status: GateL2Status.Skipped, SkippedBy: GateL2SkipReason.Lane, Score: null, Judges: null };

    // ADR-0023 D5: the post-hoc audit of an accepted Light-lane decision. A finding is an
    // L2 fail on an L1 pass; it yields a NEW superseding decision in ReviewQueue (the
    // sealed original is never mutated). Null when the audit agrees or the original was
    // not an accepted L1 pass.
    public static AcceptanceDecision? SupersedeOnAudit(
        AcceptanceDecision original,
        GateL2Result auditL2,
        string policyVersion,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(auditL2);
        ArgumentException.ThrowIfNullOrEmpty(policyVersion);

        if (original.Verdict != AcceptanceVerdict.Accepted
            || original.GateL1.Status != GateStatus.Pass
            || auditL2.Status != GateL2Status.Fail)
        {
            return null;
        }

        return SupersedeForReview(original, auditL2, policyVersion, createdAt);
    }

    // ADR-0023 D5: a superseding ReviewQueue decision whatever the audit scored, for an audit
    // that found its record already tampered with. The sealed original is never mutated.
    public static AcceptanceDecision SupersedeForReview(
        AcceptanceDecision original,
        GateL2Result auditL2,
        string policyVersion,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(auditL2);
        ArgumentException.ThrowIfNullOrEmpty(policyVersion);

        return original with
        {
            DecisionId = original.DecisionId + "-audit",
            Verdict = AcceptanceVerdict.ReviewQueue,
            NextAction = NextAction.EscalateHuman,
            GateL2 = auditL2,
            DecidedBy = new DecidedBy(PolicyVersion: policyVersion),
            CreatedAt = createdAt,
            LedgerEventRef = null,
        };
    }
}
