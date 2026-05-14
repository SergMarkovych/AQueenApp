using AQueen.Types.Gateway;

namespace AQueen.App.Engine.ModelGateway;

// The single typed surface for every LLM call in AQueen. No other component
// references the Anthropic SDK directly — see ADR-0002 and runtime-security §3.
public interface IModelGateway
{
    Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct);
}
