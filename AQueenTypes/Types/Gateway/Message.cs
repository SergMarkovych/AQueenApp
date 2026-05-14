using AQueen.Types.Enums;

namespace AQueen.Types.Gateway;

public sealed record Message(
    MessageRole Role,
    IReadOnlyList<ContentBlock> Content);
