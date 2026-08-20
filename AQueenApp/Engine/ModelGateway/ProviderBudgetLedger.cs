using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.ModelGateway;

// Tracks cumulative token/cost spend per provider and gates a call against its
// configured budget. A provider with no configured budget (or with null caps) is
// always unlimited. Spend is recorded from each successful call's ModelUsage, whose
// Cost was already computed via ModelPricingTable at the per-provider gateway.
//
// Gating is atomic reserve-then-commit rather than check-then-act: TryReserve books
// a conservative per-call estimate against the provider inside the lock, so N
// concurrent calls can overshoot a cost cap by at most one estimate (not N-1). The
// estimate is released and replaced by the real cost in Record, or released alone in
// ReleaseReservation when the call path throws. Thread-safe: the owning gateway is a
// singleton and calls can be concurrent.
internal sealed class ProviderBudgetLedger
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ProviderBudget> _budgets;
    private readonly Dictionary<string, Accumulated> _spend;
    private readonly decimal _estimatePerCall;
    private long _costParseFailures;

    public ProviderBudgetLedger(IReadOnlyDictionary<string, ProviderBudget> budgets, decimal estimatePerCall)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(estimatePerCall);
        _budgets = budgets is null
            ? new Dictionary<string, ProviderBudget>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, ProviderBudget>(budgets, StringComparer.OrdinalIgnoreCase);
        _spend = new Dictionary<string, Accumulated>(StringComparer.OrdinalIgnoreCase);
        _estimatePerCall = estimatePerCall;
    }

    // Count of cost strings that could not be parsed as invariant USD and were booked
    // as zero. A non-zero value means a spend guardrail silently under-counted and the
    // pricing table emitted something other than invariant USD — a bug, not free spend.
    public long CostParseFailures
    {
        get { lock (_gate) { return _costParseFailures; } }
    }

    // Atomically decide whether a call may proceed and, if so, reserve one estimate
    // against the provider. Rejects when committed + already-reserved spend has reached
    // the cost cap, or committed tokens have reached the token cap. The reservation
    // must be balanced by exactly one Record or ReleaseReservation.
    public bool TryReserve(string provider)
    {
        lock (_gate)
        {
            _spend.TryGetValue(provider, out var acc);

            if (_budgets.TryGetValue(provider, out var budget))
            {
                if (budget.MaxCostUsd is decimal maxCost && acc.CostUsd + acc.ReservedUsd >= maxCost)
                {
                    return false;
                }

                if (budget.MaxTokens is long maxTokens && acc.Tokens >= maxTokens)
                {
                    return false;
                }
            }

            _spend[provider] = acc with { ReservedUsd = acc.ReservedUsd + _estimatePerCall };
            return true;
        }
    }

    // Commit a reserved call: release the estimate and book the real cost/tokens. A
    // successful response with null usage is never discarded here — it books nothing
    // and still releases the reservation (the caller returns the response).
    public void Record(string provider, ModelUsage usage)
    {
        var tokens = usage is null
            ? 0L
            : (long)usage.InputTokens
              + usage.OutputTokens
              + usage.CacheReadTokens
              + usage.CacheCreationTokens;

        lock (_gate)
        {
            var cost = usage is null ? 0m : ParseUsd(usage.Cost);
            _spend.TryGetValue(provider, out var acc);
            _spend[provider] = new Accumulated(
                acc.CostUsd + cost,
                acc.Tokens + tokens,
                acc.ReservedUsd - _estimatePerCall);
        }
    }

    // Release a reservation without booking spend (the call path threw before commit).
    public void ReleaseReservation(string provider)
    {
        lock (_gate)
        {
            _spend.TryGetValue(provider, out var acc);
            _spend[provider] = acc with { ReservedUsd = acc.ReservedUsd - _estimatePerCall };
        }
    }

    // ParseUsd increments _costParseFailures under the caller's lock (Record). The
    // pricing table emits invariant-culture USD; a non-USD currency or an unparseable
    // amount is a bug we must surface as a counted failure rather than fold into the
    // spend guardrail as free (zero) spend.
    private decimal ParseUsd(Money cost)
    {
        if (string.Equals(cost.Currency, "USD", StringComparison.OrdinalIgnoreCase)
            && decimal.TryParse(cost.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        _costParseFailures++;
        return 0m;
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Accumulated(decimal CostUsd, long Tokens, decimal ReservedUsd);
}
