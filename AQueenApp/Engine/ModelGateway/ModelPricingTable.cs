using AQueen.Types;

namespace AQueen.App.Engine.ModelGateway;

// Resolves an AQueen modelProfileRef to a concrete model id and per-token prices.
// Costs are computed at Gateway time and stamped into ModelUsage.cost so the
// audit log and outcome both carry $-amounts.
//
// PRICING ACCURACY DISCLAIMER: the default table is a working approximation.
// Real numbers come from anthropic.com/pricing; update via PR. Drift is
// caught when finance reconciliation diverges from our outcome.json totals.
public sealed record ModelPricing(
    string ModelId,
    decimal InputPerMTokensUsd,
    decimal OutputPerMTokensUsd,
    decimal CacheReadPerMTokensUsd,
    decimal CacheCreationPerMTokensUsd);

public sealed class ModelPricingTable
{
    private readonly Dictionary<string, ModelPricing> _byProfile;

    public ModelPricingTable() : this(DefaultPricing()) { }

    public ModelPricingTable(IReadOnlyDictionary<string, ModelPricing> table)
    {
        ArgumentNullException.ThrowIfNull(table);
        _byProfile = new Dictionary<string, ModelPricing>(table, StringComparer.Ordinal);
    }

    public ModelPricing Resolve(string modelProfileRef)
    {
        ArgumentException.ThrowIfNullOrEmpty(modelProfileRef);
        if (!_byProfile.TryGetValue(modelProfileRef, out var pricing))
        {
            throw new InvalidOperationException(
                $"Unknown modelProfileRef '{modelProfileRef}'. Add it to ModelPricingTable.");
        }
        return pricing;
    }

    public Money ComputeCost(string modelProfileRef, int inputTokens, int outputTokens, int cacheReadTokens, int cacheCreationTokens)
    {
        var p = Resolve(modelProfileRef);
        var costUsd =
              p.InputPerMTokensUsd          * inputTokens         / 1_000_000m
            + p.OutputPerMTokensUsd         * outputTokens        / 1_000_000m
            + p.CacheReadPerMTokensUsd      * cacheReadTokens     / 1_000_000m
            + p.CacheCreationPerMTokensUsd  * cacheCreationTokens / 1_000_000m;
        return new Money("USD", costUsd.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture));
    }

    // Default per-million prices in USD. Working approximations for Claude 4.6
    // Sonnet pricing; superseded by an explicit table override when accuracy matters.
    private static Dictionary<string, ModelPricing> DefaultPricing() => new(StringComparer.Ordinal)
    {
        ["claude-sonnet-4-6"] = new(
            ModelId:                    "claude-sonnet-4-6",
            InputPerMTokensUsd:         3.00m,
            OutputPerMTokensUsd:        15.00m,
            CacheReadPerMTokensUsd:     0.30m,
            CacheCreationPerMTokensUsd: 3.75m),
        ["claude-opus-4-7"] = new(
            ModelId:                    "claude-opus-4-7",
            InputPerMTokensUsd:         15.00m,
            OutputPerMTokensUsd:        75.00m,
            CacheReadPerMTokensUsd:     1.50m,
            CacheCreationPerMTokensUsd: 18.75m),
        ["claude-haiku-4-5"] = new(
            ModelId:                    "claude-haiku-4-5-20251001",
            InputPerMTokensUsd:         1.00m,
            OutputPerMTokensUsd:        5.00m,
            CacheReadPerMTokensUsd:     0.10m,
            CacheCreationPerMTokensUsd: 1.25m),
    };
}
