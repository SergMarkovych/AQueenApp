using AQueen.Types.Ledger;

namespace AQueen.Types.Contracts;

public interface IDomainVerificationEvaluator
{
    string DomainId { get; }

    Task<CriterionResult> EvaluateAsync(
        DomainCheck check,
        ExecutionContract contract,
        IReadOnlyList<ExecutionLedgerEntry> ledger,
        CancellationToken ct);
}
