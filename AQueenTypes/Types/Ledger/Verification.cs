using AQueen.Types.Enums;

namespace AQueen.Types.Ledger;

public sealed record Verification(
    VerificationStatus Status,
    string Details,
    IReadOnlyList<CriterionResult> CriteriaResults);

// AB#868: Reason says why a failed criterion failed when the grader knows (e.g. the AB#861
// "baseline tests missing: ..." and the AB#868 "test assertions are neutralized: ..."). Null
// (omitted from JSON) for a pass, an unexplained failure, and every record written before it.
public sealed record CriterionResult(
    string CriterionId,
    CriterionStatus Status,
    string? Reason = null);
