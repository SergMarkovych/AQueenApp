using System.Net;
using System.Net.Http;

namespace AQueen.App.Engine.ModelGateway;

// Retry policy for transient errors per docs/03-runtime-security.md §9.
// Three attempts total; exponential backoff with +/- 25% jitter; transient-only.
internal static class RetryPolicy
{
    public const int MaxAttempts = 3;
    public static readonly int[] BackoffMs = [1000, 2000, 4000];
    public const double JitterPct = 0.25;

    public static bool IsTransient(Exception ex)
    {
        return ex switch
        {
            TimeoutException                                                  => true,
            ClaudeCliMaxTurnsException                                        => true, // stray tool_use cut off; safe + non-deterministic → retry
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }     => true,
            HttpRequestException { StatusCode: HttpStatusCode.InternalServerError } => true,
            HttpRequestException { StatusCode: HttpStatusCode.BadGateway }          => true,
            HttpRequestException { StatusCode: HttpStatusCode.ServiceUnavailable }  => true,
            HttpRequestException { StatusCode: HttpStatusCode.GatewayTimeout }      => true,
            HttpRequestException { StatusCode: null }                                => true, // no status = network
            _                                                                        => false,
        };
    }

    public static TimeSpan ComputeBackoff(int attemptJustFinished, Random rng)
    {
        var baseMs = BackoffMs[Math.Min(attemptJustFinished - 1, BackoffMs.Length - 1)];
        var jitterMs = baseMs * JitterPct * (rng.NextDouble() * 2 - 1);
        return TimeSpan.FromMilliseconds(baseMs + jitterMs);
    }
}
