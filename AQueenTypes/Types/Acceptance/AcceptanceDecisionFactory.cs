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
        var l2Pass = gateL2 is null || gateL2.Status == GateL2Status.Pass;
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
}
