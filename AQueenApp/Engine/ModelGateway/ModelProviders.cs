using System.Net;
using System.Text;

namespace AQueen.App.Engine.ModelGateway;

// AB#822 model provenance: the provider identifiers (the same values
// ModelGateway:Provider and GatewayResilience:FallbackChain accept) and the
// host / location derivation shared by the gateways' audit rows and
// GET /api/system/model. A host is a base address's authority only
// (host[:port]) — userinfo, path and query are never carried, so a
// credential embedded in a configured URL cannot reach an audit row or the API.
internal static class ModelProviders
{
    public const string Anthropic = "anthropic";

    public const string ClaudeCli = "claude-cli";

    public const string Ollama = "ollama";

    public const string LlamaCpp = "llamacpp";

    // The Anthropic SDK client is constructed without a base-URL override
    // (AnthropicMessagesClient), so every call goes to the SDK's default endpoint.
    public const string AnthropicHost = "api.anthropic.com";

    // Longest server-reported model id kept on a response and its audit row.
    public const int MaxServerModelIdLength = 256;

    // Maps a configured provider name onto its canonical identifier the way the
    // single-provider DI selection does: case-insensitive, and anything that is
    // not ollama / llamacpp / claude-cli selects the Anthropic gateway.
    public static string Canonical(string? provider)
    {
        var name = provider?.Trim();
        if (string.Equals(name, Ollama, StringComparison.OrdinalIgnoreCase))
        {
            return Ollama;
        }

        if (string.Equals(name, LlamaCpp, StringComparison.OrdinalIgnoreCase))
        {
            return LlamaCpp;
        }

        return string.Equals(name, ClaudeCli, StringComparison.OrdinalIgnoreCase) ? ClaudeCli : Anthropic;
    }

    // A model id reported by an HTTP model server is untrusted input that lands in
    // every audit row: control characters are dropped and the rest is capped at
    // MaxServerModelIdLength (never ending on half a surrogate pair). Null when
    // nothing is left, so the caller falls back to its configured model id.
    public static string? SanitizeServerModelId(string? reported)
    {
        if (string.IsNullOrEmpty(reported))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(reported.Length, MaxServerModelIdLength));
        foreach (var c in reported)
        {
            if (builder.Length == MaxServerModelIdLength)
            {
                break;
            }

            if (!char.IsControl(c))
            {
                builder.Append(c);
            }
        }

        if (builder.Length > 0 && char.IsHighSurrogate(builder[^1]))
        {
            builder.Length--;
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    public static string? HostOf(Uri? baseAddress)
        => baseAddress is { IsAbsoluteUri: true } && !string.IsNullOrEmpty(baseAddress.Host)
            ? baseAddress.Authority
            : null;

    public static string? HostOf(string? baseUrl)
        => Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri) ? HostOf(uri) : null;

    // cloud: the Anthropic API and the claude CLI (a local process, but the model
    // runs on Anthropic's side). local: a loopback host, or a local-server provider
    // with no resolvable host. remote: a local-server provider on another machine.
    public static bool IsCloud(string provider)
        => provider is Anthropic or ClaudeCli;

    public static bool IsLoopback(string? host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (!Uri.TryCreate("http://" + host, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback
            || (IPAddress.TryParse(uri.DnsSafeHost, out var address) && IPAddress.IsLoopback(address));
    }
}
