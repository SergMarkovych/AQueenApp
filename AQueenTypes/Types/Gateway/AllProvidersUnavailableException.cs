namespace AQueen.Types.Gateway;

// Typed terminal signal: every provider in the configured fallback chain was
// exhausted (retry-exhausted, non-transient failure, circuit-open, or
// budget-exhausted). Carries the per-provider reasons so a consumer can decide
// what to do. AB#752 consumes this to route the run to review_queue; the gateway
// layer only exposes the signal and never maps it itself.
public sealed class AllProvidersUnavailableException : Exception
{
    public IReadOnlyList<ProviderFailure> Failures { get; }

    public AllProvidersUnavailableException(IReadOnlyList<ProviderFailure> failures)
        : base(BuildMessage(failures))
    {
        Failures = failures ?? [];
    }

    private static string BuildMessage(IReadOnlyList<ProviderFailure> failures)
    {
        if (failures is null || failures.Count == 0)
        {
            return "All model providers are unavailable.";
        }

        var detail = string.Join("; ", failures.Select(f => $"{f.ProviderName}: {f.Reason}"));
        return $"All model providers are unavailable. Failures: {detail}";
    }
}
