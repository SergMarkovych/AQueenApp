using AQueen.Types.Enums;

namespace AQueen.Types.Ledger;

public sealed record Verification(
    VerificationStatus Status,
    string Details,
    IReadOnlyList<CriterionResult> CriteriaResults);

// AB#868: Reason says why a failed criterion failed when the grader knows (e.g. the AB#861
// "baseline tests missing: ..." and the AB#868 "test assertions are neutralized: ..."). Null
// (omitted from JSON) for a pass, an unexplained failure, and every record written before it.
// At most MaxReasonLength characters: a longer one is cut and ends with TruncatedSuffix.
public sealed record CriterionResult(
    string CriterionId,
    CriterionStatus Status,
    string? Reason = null)
{
    public const int MaxReasonLength = 2000;

    public const string TruncatedSuffix = "…(truncated)";

    private readonly string? _reason = Cap(Reason);

    public string? Reason
    {
        get => _reason;
        init => _reason = Cap(value);
    }

    private static string? Cap(string? reason)
        => reason is null || reason.Length <= MaxReasonLength
            ? reason
            : string.Concat(reason.AsSpan(0, MaxReasonLength - TruncatedSuffix.Length), TruncatedSuffix);
}
