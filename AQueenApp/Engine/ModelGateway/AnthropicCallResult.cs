using AQueen.Types.Enums;
using AQueen.Types.Gateway;

namespace AQueen.App.Engine.ModelGateway;

// SDK-translated result returned by IAnthropicMessagesClient. The Gateway wraps
// this with CallId, attempt, durations, ModelId and cost to produce the public
// ModelResponse — keeping ModelResponse construction in one place.
internal sealed record AnthropicCallResult(
    IReadOnlyList<ContentBlock> Content,
    StopReason StopReason,
    int InputTokens,
    int OutputTokens,
    int CacheReadTokens,
    int CacheCreationTokens);
