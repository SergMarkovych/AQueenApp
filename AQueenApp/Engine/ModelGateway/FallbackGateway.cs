using System.Net;
using System.Net.Http;
using AQueen.Types.Configurations;
using AQueen.Types.Gateway;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.ModelGateway;

// IModelGateway composite (AB#755): tries an ordered chain of per-provider
// gateways. A provider is skipped when its breaker is Open or its budget is
// exhausted; a provider that throws (retry already exhausted inside it, or a
// non-transient failure) trips its breaker and the chain fails over to the next
// provider. The first success is returned and its usage is booked against that
// provider's budget. When every provider is exhausted it throws
// AllProvidersUnavailableException carrying the per-provider reasons. Caller
// cancellation propagates and never trips a breaker. Registered as IModelGateway
// only when a fallback chain is configured; otherwise the legacy single-provider
// registration stands and this type is never constructed.
public sealed class FallbackGateway : IModelGateway
{
    private readonly IReadOnlyList<GatewayProvider> _chain;
    private readonly Dictionary<string, CircuitBreaker> _breakers;
    private readonly ProviderBudgetLedger _budgets;

    public FallbackGateway(
        IReadOnlyList<GatewayProvider> chain,
        IOptions<GatewayResilienceOptions> options,
        TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        if (chain.Count == 0)
        {
            throw new ArgumentException("FallbackGateway requires at least one provider.", nameof(chain));
        }

        var opts = options.Value;
        var cooldown = TimeSpan.FromSeconds(opts.CooldownSeconds);

        _chain = chain;
        _breakers = new Dictionary<string, CircuitBreaker>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in chain)
        {
            if (_breakers.ContainsKey(provider.Name))
            {
                throw new ArgumentException(
                    $"Duplicate provider '{provider.Name}' in the fallback chain.", nameof(chain));
            }
            _breakers[provider.Name] = new CircuitBreaker(opts.FailureThreshold, cooldown, clock);
        }

        _budgets = new ProviderBudgetLedger(opts.ProviderBudgets, opts.EstimatedCostPerCallUsd);
    }

    public async Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var failures = new List<ProviderFailure>(_chain.Count);

        foreach (var provider in _chain)
        {
            var breaker = _breakers[provider.Name];

            if (!breaker.TryAcquire())
            {
                failures.Add(new ProviderFailure(provider.Name, "circuit-open", null));
                continue;
            }

            if (!_budgets.TryReserve(provider.Name))
            {
                // Reserve failed => no estimate was booked; a probe admitted above must
                // be abandoned so the breaker isn't left with a phantom in-flight probe.
                breaker.AbandonProbe();
                failures.Add(new ProviderFailure(provider.Name, "budget-exhausted", null));
                continue;
            }

            var committed = false;
            try
            {
                var response = await provider.Gateway.CallAsync(request, ct).ConfigureAwait(false);
                breaker.RecordSuccess();
                _budgets.Record(provider.Name, response.Usage);
                committed = true;
                return response;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller cancellation is not a provider fault: don't trip the breaker,
                // but abandon an admitted probe so it isn't bricked half-open forever.
                breaker.AbandonProbe();
                throw;
            }
            catch (Exception ex) when (IsNonTransientClientError(ex))
            {
                // Deterministic client error (a 4xx other than 408/429): retrying or
                // failing over just replays the poison request and would eventually trip
                // every provider's breaker. Surface it immediately without recording a
                // breaker failure; abandon any admitted probe (a client error is no
                // signal about provider health).
                breaker.AbandonProbe();
                throw;
            }
            catch (Exception ex)
            {
                breaker.RecordFailure();
                failures.Add(new ProviderFailure(provider.Name, ex.Message, ex.GetType().Name));
            }
            finally
            {
                if (!committed)
                {
                    _budgets.ReleaseReservation(provider.Name);
                }
            }
        }

        throw new AllProvidersUnavailableException(failures);
    }

    // Non-transient client errors are 4xx HTTP failures other than 408 (Request
    // Timeout) and 429 (Too Many Requests), which are transient. HTTP status is the
    // only signal reliably carried across the provider boundary (HttpRequestException
    // .StatusCode); anything without a 4xx status (5xx, timeout, network, or an
    // unclassified exception) is treated as transient and trips the breaker + fails
    // over, preserving the conservative default.
    private static bool IsNonTransientClientError(Exception ex)
        => ex is HttpRequestException { StatusCode: { } status }
           && (int)status >= 400
           && (int)status < 500
           && status != HttpStatusCode.RequestTimeout
           && status != HttpStatusCode.TooManyRequests;
}
