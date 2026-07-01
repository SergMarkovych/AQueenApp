namespace AQueen.Types.Configurations
{
    // Model Gateway resilience (AB#755). Bound from the "GatewayResilience" config
    // section. When FallbackChain is empty the gateway layer keeps its exact
    // single-provider behavior; a non-empty chain switches IModelGateway to the
    // FallbackGateway composite over the named providers, in order.
    public class GatewayResilienceOptions
    {
        public const string SectionName = "GatewayResilience";

        // Consecutive provider failures that trip a provider's breaker from
        // Closed to Open.
        public int FailureThreshold { get; set; } = 5;

        // How long a breaker stays Open before admitting a single HalfOpen probe.
        public int CooldownSeconds { get; set; } = 60;

        // Ordered provider names to try. Valid entries: "anthropic", "ollama",
        // "llamacpp", "claude-cli". Empty => single-provider (legacy) behavior.
        public string[] FallbackChain { get; set; } = [];

        // Per-provider spend caps keyed by provider name. A provider absent from
        // this map (or with null caps) is unlimited. A provider already at or over
        // its cap is skipped and the chain fails over to the next provider.
        public Dictionary<string, ProviderBudget> ProviderBudgets { get; } = new();
    }

    public class ProviderBudget
    {
        // Cumulative USD cost cap. Null => no cost cap.
        public decimal? MaxCostUsd { get; set; }

        // Cumulative token cap (input + output + cache read + cache creation).
        // Null => no token cap.
        public long? MaxTokens { get; set; }
    }
}
