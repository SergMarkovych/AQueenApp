using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

public sealed record HumanGatePolicy(IReadOnlyList<ActionKind> RequireApprovalFor);
