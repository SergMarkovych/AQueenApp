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

        // Conservative USD estimate reserved against a provider's cost cap for the
        // duration of an in-flight call, so concurrent calls can't collectively
        // overshoot the cap by more than one estimate. The real cost replaces the
        // estimate when the call completes. Must be positive.
        // Note: when a call's actual cost exceeds this estimate, the per-provider cap
        // can be overshot by (actualCost - estimate); set it >= the typical per-call
        // cost so a single committed call never blows the cap.
        public decimal EstimatedCostPerCallUsd { get; set; } = 0.05m;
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
