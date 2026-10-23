namespace AQueen.App.Engine.Runtime;

// AB#818: the environment a child process that runs repo code (dotnet test via
// run_tests / criteria verification / reference tests) inherits from the host.
// That code is the repo's own MSBuild targets and tests, so host secrets are removed
// before the start. A denylist, not an allowlist: restore and the SDK keep working.
//
// Removed (names compared case-insensitively):
//   - ANTHROPIC_* and AQUEEN_LEDGER_HMAC_KEY;
//   - managed-identity and workload-identity variables (AB#850): IDENTITY_ENDPOINT /
//     IDENTITY_HEADER (App Service), MSI_ENDPOINT / MSI_SECRET (older App Service,
//     Cloud Shell), IDENTITY_SERVER_THUMBPRINT (Service Fabric), IMDS_ENDPOINT (Arc),
//     AZURE_FEDERATED_TOKEN_FILE and the AZURE_CLIENT_CERTIFICATE_* pair. With them a
//     child could mint the app's Entra token (names from MSAL's and Azure.Identity's
//     EnvironmentVariables);
//   - configuration sections CommsClient / Comms / Telegram ("__" or ":" form);
//   - any name containing ApiKey, BotToken, HmacKey, Secret, Password, Passwd,
//     Credential or Token, matched with '_' and ':' ignored, so COMMS_API_KEY and
//     BOT_TOKEN count too;
//   - any name ending in _PAT (AZURE_DEVOPS_EXT_PAT, GH_PAT; *_PATH is unaffected).
// A DOTNET_ / ASPNETCORE_ prefix is host configuration (DOTNET_CommsClient__ApiKey
// binds CommsClient:ApiKey), so the rules also run on the name without it.
// Kept: NUGET_*, VSS_NUGET_* and NuGetPackageSourceCredentials_* are never removed
// (restore and its private-feed credentials), checked before every rule;
// DOTNET_* is removed only when the name after "DOTNET_" matches a rule above.
//
// IsHostCredential is the AQueen-specific subset (ledger key, managed identity, Comms /
// Telegram configuration, HmacKey / BotToken) with no exemptions and no ANTHROPIC_ rule, for
// child processes that keep their own broader scrub (ClaudeCliProcess).
//
// IsSecretForClaudeCli (AB#833) is IsSecret for a claude CLI child: ANTHROPIC_* and
// CLAUDE_* are kept because the CLI reads its own configuration from them.
internal static class ChildEnvironment
{
    private const string PersonalAccessTokenSuffix = "_PAT";

    private static readonly string[] ExemptPrefixes = ["NUGET_", "VSS_NUGET_", "NuGetPackageSourceCredentials_"];

    private static readonly string[] HostConfigurationPrefixes = ["DOTNET_", "ASPNETCORE_"];

    private static readonly string[] HostCredentialNames =
    [
        "AQUEEN_LEDGER_HMAC_KEY",
        "IDENTITY_ENDPOINT",
        "IDENTITY_HEADER",
        "IDENTITY_SERVER_THUMBPRINT",
        "IMDS_ENDPOINT",
        "MSI_ENDPOINT",
        "MSI_SECRET",
        "AZURE_FEDERATED_TOKEN_FILE",
        "AZURE_CLIENT_CERTIFICATE_PATH",
        "AZURE_CLIENT_CERTIFICATE_PASSWORD",
    ];

    private static readonly string[] HostCredentialPrefixes =
        ["CommsClient__", "CommsClient:", "Comms__", "Comms:", "Telegram__", "Telegram:"];

    private static readonly string[] HostCredentialFragments = ["HMACKEY", "BOTTOKEN"];

    private static readonly string[] SecretPrefixes = ["ANTHROPIC_"];

    private static readonly string[] ClaudeCliPrefixes = ["ANTHROPIC_", "CLAUDE_"];

    private static readonly string[] SecretFragments = ["APIKEY", "SECRET", "PASSWORD", "PASSWD", "CREDENTIAL", "TOKEN"];

    // Removes every secret-shaped variable in place; returns the removed names.
    internal static IReadOnlyList<string> Scrub(IDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var removed = environment.Keys.Where(IsSecret).ToList();
        foreach (var name in removed)
        {
            environment.Remove(name);
        }

        return removed;
    }

    internal static bool IsSecret(string name)
    {
        if (string.IsNullOrEmpty(name) || ExemptPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return MatchesInAnyForm(name, candidate =>
            MatchesHostCredential(candidate)
            || SecretPrefixes.Any(prefix => candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            || ContainsFragment(candidate, SecretFragments)
            || candidate.EndsWith(PersonalAccessTokenSuffix, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsSecretForClaudeCli(string name)
        => IsSecret(name) && !ClaudeCliPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    internal static bool IsHostCredential(string name)
        => !string.IsNullOrEmpty(name) && MatchesInAnyForm(name, MatchesHostCredential);

    // The name as given, and again without a DOTNET_ / ASPNETCORE_ configuration prefix.
    private static bool MatchesInAnyForm(string name, Func<string, bool> rule)
    {
        var configurationName = HostConfigurationPrefixes
            .Where(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(prefix => name[prefix.Length..])
            .FirstOrDefault();
        return rule(name) || (configurationName is not null && rule(configurationName));
    }

    private static bool MatchesHostCredential(string name)
        => HostCredentialNames.Any(secret => string.Equals(name, secret, StringComparison.OrdinalIgnoreCase))
            || HostCredentialPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            || ContainsFragment(name, HostCredentialFragments);

    private static bool ContainsFragment(string name, string[] fragments)
    {
        var compact = name.Replace("_", string.Empty, StringComparison.Ordinal).Replace(":", string.Empty, StringComparison.Ordinal);
        return fragments.Any(fragment => compact.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }
}
