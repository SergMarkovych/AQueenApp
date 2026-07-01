using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using AQueen.Types.Configurations;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.ModelGateway;

// Tracks cumulative token/cost spend per provider and answers whether a provider
// has reached its configured budget. A provider with no configured budget (or with
// null caps) is always unlimited. Spend is recorded from each successful call's
// ModelUsage, whose Cost was already computed via ModelPricingTable at the
// per-provider gateway. Thread-safe: the owning gateway is a singleton.
internal sealed class ProviderBudgetLedger
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ProviderBudget> _budgets;
    private readonly Dictionary<string, Accumulated> _spend;

    public ProviderBudgetLedger(IReadOnlyDictionary<string, ProviderBudget> budgets)
    {
        _budgets = budgets is null
            ? new Dictionary<string, ProviderBudget>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, ProviderBudget>(budgets, StringComparer.OrdinalIgnoreCase);
        _spend = new Dictionary<string, Accumulated>(StringComparer.OrdinalIgnoreCase);
    }

    public bool IsExhausted(string provider)
    {
        lock (_gate)
        {
            if (!_budgets.TryGetValue(provider, out var budget))
            {
                return false;
            }

            _spend.TryGetValue(provider, out var acc);

            if (budget.MaxCostUsd is decimal maxCost && acc.CostUsd >= maxCost)
            {
                return true;
            }

            if (budget.MaxTokens is long maxTokens && acc.Tokens >= maxTokens)
            {
                return true;
            }

            return false;
        }
    }

    public void Record(string provider, ModelUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);

        var cost = ParseUsd(usage.Cost.Amount);
        var tokens = (long)usage.InputTokens
                     + usage.OutputTokens
                     + usage.CacheReadTokens
                     + usage.CacheCreationTokens;

        lock (_gate)
        {
            _spend.TryGetValue(provider, out var acc);
            _spend[provider] = new Accumulated(acc.CostUsd + cost, acc.Tokens + tokens);
        }
    }

    private static decimal ParseUsd(string amount)
        => decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0m;

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Accumulated(decimal CostUsd, long Tokens);
}
