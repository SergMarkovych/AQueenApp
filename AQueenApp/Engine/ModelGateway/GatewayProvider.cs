namespace AQueen.App.Engine.ModelGateway;

// One named entry in a FallbackGateway chain: the provider's config name (used for
// its breaker and budget bookkeeping and in failure reasons) paired with the
// concrete per-provider gateway it delegates to.
public sealed record GatewayProvider(string Name, IModelGateway Gateway);
