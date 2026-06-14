namespace AQueen.Types.Contracts;

// Thrown when a sealed ExecutionContract fails ContractValidator before
// execution begins (Queen.RunAsync gate). Carries the full violation list so
// the run can be recorded Failed with the concrete reasons. The contract is
// never persisted and the Ant never runs once this is thrown.
public sealed class ContractValidationException : Exception
{
    public IReadOnlyList<string> Violations { get; }

    public ContractValidationException(IReadOnlyList<string> violations)
        : base("Contract validation failed before execution: " + string.Join("; ", violations ?? []))
    {
        Violations = violations ?? [];
    }
}
