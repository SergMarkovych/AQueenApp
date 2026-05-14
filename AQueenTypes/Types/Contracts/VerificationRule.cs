using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

public sealed record VerificationRule(
    string Id,
    ActionKind AppliesTo,
    CheckSpec Check);
