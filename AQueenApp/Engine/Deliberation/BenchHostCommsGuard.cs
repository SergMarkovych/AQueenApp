using AQueen.Types.Configurations;

namespace AQueen.App.Engine.Deliberation;

// AB#715: a host started with --bench-non-isolated is a bench host, and a bench host must never
// reach the owner's live Comms: every ask_owner would page the owner and park the serial run
// queue for the answer timeout (the Phase 3 bench did exactly that). So the effective CommsClient
// base address must be an absolute URL that is not the live Comms (loopback:5113, or the
// BenchHost:LiveCommsUrl a deployment adds), and the inbox consumer must be off. The extra live
// URL can only add a refusal, never remove the loopback:5113 one.
public static class BenchHostCommsGuard
{
    public const string DefaultLiveCommsUrl = "http://localhost:5113";

    public const string LiveCommsUrlKey = "BenchHost:LiveCommsUrl";

    // Null when the bench host may start with these Comms settings, else why it may not.
    public static string Validate(string commsBaseAddress, bool inboxConsumerEnabled, string extraLiveCommsUrl)
    {
        if (inboxConsumerEnabled)
        {
            return $"{BenchNonIsolatedSwitch.Argument} starts a bench host, which must not poll the live Comms inbox: "
                + "InboxConsumer:Enabled must be false. Start bench hosts through tools/bench/start-bench-host.ps1.";
        }

        var endpoint = Endpoint(commsBaseAddress);
        if (endpoint is null)
        {
            return $"{BenchNonIsolatedSwitch.Argument} starts a bench host, and its CommsClient:BaseAddress '{commsBaseAddress}' is not "
                + "an absolute URL, so it cannot be shown not to be the live Comms. Start bench hosts through "
                + "tools/bench/start-bench-host.ps1, which points them at a dead endpoint.";
        }

        foreach (var live in new[] { DefaultLiveCommsUrl, extraLiveCommsUrl })
        {
            if (!string.IsNullOrWhiteSpace(live) && string.Equals(endpoint, Endpoint(live), StringComparison.Ordinal))
            {
                return $"{BenchNonIsolatedSwitch.Argument} starts a bench host, and its CommsClient:BaseAddress {commsBaseAddress} is the "
                    + "live Comms: every ask_owner would page the owner and park the run queue. Start bench hosts through "
                    + "tools/bench/start-bench-host.ps1, which points them at a dead endpoint (AB#715).";
            }
        }

        return null;
    }

    private static string Endpoint(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        var host = uri.Host.Trim('[', ']').ToLowerInvariant();
        if (host is "localhost" or "127.0.0.1" or "::1")
        {
            host = "loopback";
        }

        return $"{host}:{uri.Port}";
    }
}
