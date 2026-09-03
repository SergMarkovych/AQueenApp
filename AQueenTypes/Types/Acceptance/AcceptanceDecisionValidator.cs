namespace AQueen.Types.Acceptance;

// Defense-in-depth born-verified check on an already-constructed (e.g. deserialized
// or hand-built) AcceptanceDecision. Strict deserialize rejects unknown fields;
// this rejects a SEMANTICALLY invalid decision — an 'accepted' verdict that does
// not satisfy the born-verified and consistency invariants. Returns violations
// rather than throwing, mirroring ContractValidator; callers decide fail-fast or
// collect.
public static class AcceptanceDecisionValidator
{
    public static IReadOnlyList<string> Validate(AcceptanceDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);

        var violations = new List<string>();

        if (!decision.FalseCompletionGuard.BornVerified)
        {
            violations.Add("invariant: falseCompletionGuard.bornVerified must be true");
        }

        if (decision.Verdict == AcceptanceVerdict.Accepted)
        {
            if (decision.GateL1.Status != GateStatus.Pass)
            {
                violations.Add("born-verified: verdict 'accepted' requires gateL1.status == pass");
            }
            if (!decision.FalseCompletionGuard.EvidencePresent)
            {
                violations.Add("born-verified: verdict 'accepted' requires falseCompletionGuard.evidencePresent == true");
            }
            if (decision.GateL2 is { Status: GateL2Status.Fail })
            {
                violations.Add("born-verified: verdict 'accepted' contradicts gateL2.status == fail");
            }
            if (decision.NextAction != NextAction.EmitCompleted)
            {
                violations.Add("consistency: verdict 'accepted' requires nextAction == emitCompleted");
            }
        }

        if (decision.Verdict == AcceptanceVerdict.ReviewQueue
            && decision.NextAction != NextAction.EscalateHuman)
        {
            violations.Add("consistency: verdict 'review_queue' requires nextAction == escalateHuman");
        }

        return violations;
    }
}
