using System.Net;
using System.Net.Http;
using AQueen.Types.Configurations;
using AQueen.Types.Gateway;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.ModelGateway;

// IModelGateway composite (AB#755): tries an ordered chain of per-provider
// gateways. A provider is skipped when its breaker is Open or its budget is
// exhausted. Two kinds of throw bypass failover and propagate directly: a
// request-poison client error (400/413/422 — deterministic across every provider)
// and caller cancellation; neither trips a breaker. Every other throw — transient
// failures and provider-config errors (401/403/404) alike — trips the throwing
// provider's breaker and fails over to the next provider, so a healthy backup can
// serve. The first success is returned and its usage is booked against that
// provider's budget. When every provider is exhausted it throws
// AllProvidersUnavailableException carrying the per-provider reasons. Registered as
// IModelGateway only when a fallback chain is configured; otherwise the legacy
// single-provider registration stands and this type is never constructed.
// Model provenance (AB#822): this composite writes no audit rows itself — each
// per-provider gateway audits its own attempts, stamping its own Provider/Host, so
// a call served after failover is attributed to the backup that actually served it.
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

            var admission = breaker.TryAcquire();
            if (admission == BreakerAdmission.Rejected)
            {
                failures.Add(new ProviderFailure(provider.Name, "circuit-open", null));
                continue;
            }

            if (!_budgets.TryReserve(provider.Name))
            {
                // Reserve failed => no estimate was booked; a probe admitted above must
                // be abandoned so the breaker isn't left with a phantom in-flight probe.
                breaker.AbandonProbe(admission);
                failures.Add(new ProviderFailure(provider.Name, "budget-exhausted", null));
                continue;
            }

            var committed = false;
            try
            {
                var response = await provider.Gateway.CallAsync(request, ct).ConfigureAwait(false);
                breaker.RecordSuccess(admission);
                _budgets.Record(provider.Name, response.Usage);
                committed = true;
                return response;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller cancellation is not a provider fault: don't trip the breaker,
                // but abandon an admitted probe so it isn't bricked half-open forever.
                breaker.AbandonProbe(admission);
                throw;
            }
            catch (Exception ex) when (IsRequestPoison(ex))
            {
                // Request-poison (400/413/422): the request itself is malformed and would
                // fail identically on every provider, so failing over just replays the
                // poison and would eventually trip every breaker. Surface it immediately
                // without recording a breaker failure; abandon any admitted probe (a
                // request error is no signal about provider health). Provider-config
                // errors (401/403/404) are NOT poison: they are provider-specific, so
                // they fall through to the failover default below.
                breaker.AbandonProbe(admission);
                throw;
            }
            catch (Exception ex)
            {
                breaker.RecordFailure(admission);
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

    // Request-poison = a request-shaped client error that is deterministic across every
    // provider (400 BadRequest, 413 PayloadTooLarge, 422 UnprocessableEntity), so
    // failing over the same request to a backup is pointless. Everything else — incl.
    // provider-config errors (401/403/404) that a healthy backup can serve, plus all
    // 5xx/timeout/network/408/429/unclassified — is NOT poison and keeps the
    // trip-breaker + failover default. HTTP status is the only signal reliably carried
    // across the provider boundary (HttpRequestException.StatusCode, same as RetryPolicy).
    private static bool IsRequestPoison(Exception ex)
        => ex is HttpRequestException { StatusCode: { } status }
           && (status == HttpStatusCode.BadRequest
               || status == HttpStatusCode.RequestEntityTooLarge
               || status == HttpStatusCode.UnprocessableEntity);
}
