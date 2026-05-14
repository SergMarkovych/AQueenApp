using AQueen.Types.Enums;

namespace AQueen.Types.Ledger;

public sealed record Verification(
    VerificationStatus Status,
    string Details,
    IReadOnlyList<CriterionResult> CriteriaResults);

public sealed record CriterionResult(
    string CriterionId,
    CriterionStatus Status);
