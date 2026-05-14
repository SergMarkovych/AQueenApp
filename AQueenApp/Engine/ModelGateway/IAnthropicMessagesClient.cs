using AQueen.Types.Gateway;

namespace AQueen.App.Engine.ModelGateway;

// Seam between AQueen and Anthropic.SDK. Takes AQueen-typed input and
// returns AQueen-typed output; no Anthropic SDK types leak across this
// boundary. Tests inject a fake to avoid hitting the real API.
internal interface IAnthropicMessagesClient
{
    Task<AnthropicCallResult> CallAsync(
        ModelRequest request,
        string modelId,
        string apiKey,
        CancellationToken ct);
}
