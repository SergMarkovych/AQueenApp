namespace AQueen.Types.Contracts;

public sealed record FailureCondition(
    string Id,
    string Description,
    CheckSpec Trigger);
