using System.Globalization;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Deliberation;

// Per-observation decorator for the shadow compile. Every call goes out as the
// compiler-shadow actor, so model-calls.jsonl and the run's agents view keep shadow spend
// apart from the run's own. A call starts only while the spend so far is under the shadow
// cap, so the cap can be overshot by at most one call; an unpriced response closes the cap
// (a spend guard that cannot count must not keep spending).
internal sealed class ShadowModelGateway(IModelGateway inner, decimal costBudgetUsd) : IModelGateway
{
    internal const string ActorId = "compiler-shadow";

    private readonly Lock _gate = new();
    private int _calls;
    private decimal _spentUsd;
    private bool _unpriced;
    private bool _exhausted;

    public int Calls
    {
        get { lock (_gate) { return _calls; } }
    }

    public decimal SpentUsd
    {
        get { lock (_gate) { return _spentUsd; } }
    }

    public bool Exhausted
    {
        get { lock (_gate) { return _exhausted; } }
    }

    public async Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_unpriced || _spentUsd >= costBudgetUsd)
            {
                _exhausted = true;
                throw new InvalidOperationException(
                    $"the compiler shadow budget of {costBudgetUsd.ToString(CultureInfo.InvariantCulture)} USD is spent");
            }
            _calls++;
        }

        var response = await inner.CallAsync(request with { CallerActorId = ActorId }, ct).ConfigureAwait(false);

        lock (_gate)
        {
            if (TryCostUsd(response?.Usage, out var cost))
            {
                _spentUsd += cost;
            }
            else
            {
                _unpriced = true;
            }
        }
        return response;
    }

    private static bool TryCostUsd(ModelUsage usage, out decimal cost)
    {
        cost = 0m;
        return usage is not null
            && string.Equals(usage.Cost.Currency, "USD", StringComparison.Ordinal)
            && decimal.TryParse(usage.Cost.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out cost)
            && cost >= 0m;
    }
}
