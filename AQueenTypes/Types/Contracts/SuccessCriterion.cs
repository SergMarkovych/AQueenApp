namespace AQueen.Types.Contracts;

public sealed record SuccessCriterion(
    string Id,
    string Description,
    CheckSpec Check);
