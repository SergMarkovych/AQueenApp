using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;

namespace AQueen.Types.Gateway;

public sealed record ModelResponse(
    Ulid CallId,
    string ModelId,
    IReadOnlyList<ContentBlock> Content,
    StopReason StopReason,
    ModelUsage Usage,
    int Attempt,
    int DurationMs,
    int TotalDurationMs);
