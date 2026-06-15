namespace AQueen.Types.Contracts;

// Thrown by the ContractCompiler when the validate-and-regenerate loop exhausts
// its attempt budget without producing a contract that passes ContractValidator
// AND carries >= 1 non-empty machine-checkable success criterion (AB#531). The
// message names the intent, the attempt count, and the last attempt's violations
// so the caller can surface why compilation failed.
public sealed class ContractCompilationException : Exception
{
    public ContractCompilationException(string intent, int attempts, IReadOnlyList<string> lastViolations)
        : base(BuildMessage(intent, attempts, lastViolations))
    {
        Intent = intent;
        Attempts = attempts;
        LastViolations = lastViolations ?? [];
    }

    public string Intent { get; }

    public int Attempts { get; }

    public IReadOnlyList<string> LastViolations { get; }

    private static string BuildMessage(string intent, int attempts, IReadOnlyList<string> lastViolations)
    {
        var violations = lastViolations is { Count: > 0 }
            ? string.Join("; ", lastViolations)
            : "(none recorded)";
        return $"Failed to compile a valid ExecutionContract for intent '{intent}' after "
            + $"{attempts} attempt(s). Last violations: {violations}";
    }
}
