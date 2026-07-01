namespace AQueen.Types.Acceptance;

// AB#753: raised when the persisted, frozen contract.json no longer hashes to the
// contract_ref the acceptance decision was issued against — the criteria-fixed-before-
// execution guarantee (TDD-for-agents). Judging a contract whose frozen bytes were
// rewritten would score the run against different criteria than were sealed, so this
// fails the review closed instead of silently judging a substituted contract.
public sealed class ContractFreezeException : Exception
{
    public ContractFreezeException(string message)
        : base(message)
    {
    }

    public ContractFreezeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ContractFreezeException()
    {
    }
}
