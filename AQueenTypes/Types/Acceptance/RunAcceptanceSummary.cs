namespace AQueen.Types.Acceptance;

// AB#839: the run list's copy of a run's acceptance decision, kept on the run row so a list
// shows the verdict without reading acceptance.json. Reason is one of RunAcceptanceReasons.
public sealed record RunAcceptanceSummary(AcceptanceVerdict Verdict, string Reason, bool EvidencePresent)
{
    public const int MaxReasonLength = 64;

    // Reason null derives it from the gates, with the dashboard's split of "not accepted":
    // both gates passing (a skipped judge counts) but no evidence is NoChanges.
    public static RunAcceptanceSummary From(AcceptanceDecision decision, string reason = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var evidencePresent = decision.FalseCompletionGuard.EvidencePresent;
        return new RunAcceptanceSummary(decision.Verdict, reason ?? ReasonOf(decision, evidencePresent), evidencePresent);
    }

    // ADR-0023 D5: what a run serves given its sealed decision and an audit record already
    // verified against it (null when none): a superseding ReviewQueue decision replaces it.
    public static RunAcceptanceSummary Served(AcceptanceDecision sealedDecision, AcceptanceAuditRecord verifiedAudit)
        => verifiedAudit?.Decision is { Verdict: AcceptanceVerdict.ReviewQueue } superseding
            ? From(superseding, RunAcceptanceReasons.AuditFinding)
            : From(sealedDecision);

    private static string ReasonOf(AcceptanceDecision decision, bool evidencePresent) => decision.Verdict switch
    {
        AcceptanceVerdict.Accepted => RunAcceptanceReasons.Passed,
        AcceptanceVerdict.ReviewQueue => RunAcceptanceReasons.AttemptsExhausted,
        _ when decision.GateL1.Status != GateStatus.Pass => RunAcceptanceReasons.ChecksFailed,
        _ when decision.GateL2 is { Status: not (GateL2Status.Pass or GateL2Status.Skipped) } => RunAcceptanceReasons.JudgeBelowBar,
        _ when !evidencePresent => RunAcceptanceReasons.NoChanges,
        _ => RunAcceptanceReasons.NotAccepted,
    };
}

public static class RunAcceptanceReasons
{
    public const string Passed = "passed";

    public const string ChecksFailed = "checks_failed";

    public const string JudgeBelowBar = "judge_below_bar";

    public const string NoChanges = "no_changes";

    public const string NotAccepted = "not_accepted";

    // Rejected on the last allowed attempt: the Critic sends it to human review.
    public const string AttemptsExhausted = "attempts_exhausted";

    // ADR-0023 D5: a post-hoc Light-lane audit superseded the decision into review.
    public const string AuditFinding = "audit_finding";

    // AB#847: an accepted decision whose seal does not verify is served for human review.
    public const string Unverified = "unverified";

    // AB#880: the run row records an audit finding whose acceptance-audit.json no longer
    // verifies or is gone; the run stays in review.
    public const string AuditRecordMissing = "audit_record_missing";

    // AB#888: the decision on disk was sealed before run binding, so no file ties it to this
    // run; the run serves the verdict its row records.
    public const string LegacyUnbound = "legacy_unbound";

    // AB#888: a legacy decision whose L2 was skipped by lane, with no verified audit record: the
    // row may say accepted, but nothing shows the audit ran, so it is served for review.
    public const string LegacyUnboundUnaudited = "legacy_unbound_unaudited";
}
