namespace AQueen.App.Engine.Exceptions;

// Thrown by IActionDispatcher when an agent action is rejected by one of the
// four ordered checks in docs/03-runtime-security.md §10.1. The Rule property
// is the contract field or rule name that the action violated.
public sealed class ContractViolationException : Exception
{
    public string Rule { get; }

    public ContractViolationException(string rule, string message)
        : base(message)
    {
        Rule = rule;
    }

    public ContractViolationException(string rule, string message, Exception inner)
        : base(message, inner)
    {
        Rule = rule;
    }
}
