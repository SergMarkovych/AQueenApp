namespace AQueen.App.Engine.Runtime;

// AB#818: the environment a child process that runs repo code (dotnet test via
// run_tests / criteria verification / reference tests) inherits from the host.
// That code is the repo's own MSBuild targets and tests, so host secrets are removed
// before the start. A denylist, not an allowlist: restore and the SDK keep working.
//
// Removed (names compared case-insensitively):
//   - ANTHROPIC_* and AQUEEN_LEDGER_HMAC_KEY;
//   - configuration sections CommsClient / Comms / Telegram ("__" or ":" form);
//   - any name containing ApiKey, BotToken, HmacKey, Secret, Password or Token,
//     matched with '_' and ':' ignored, so COMMS_API_KEY and BOT_TOKEN count too.
// A DOTNET_ / ASPNETCORE_ prefix is host configuration (DOTNET_CommsClient__ApiKey
// binds CommsClient:ApiKey), so the rules also run on the name without it.
// Kept: NUGET_* and VSS_NUGET_* are never removed (restore and feed credentials);
// DOTNET_* is removed only when the name after "DOTNET_" matches a rule above.
internal static class ChildEnvironment
{
    private static readonly string[] ExemptPrefixes = ["NUGET_", "VSS_NUGET_"];

    private static readonly string[] HostConfigurationPrefixes = ["DOTNET_", "ASPNETCORE_"];

    private static readonly string[] SecretNames = ["AQUEEN_LEDGER_HMAC_KEY"];

    private static readonly string[] SecretPrefixes =
        ["ANTHROPIC_", "CommsClient__", "CommsClient:", "Comms__", "Comms:", "Telegram__", "Telegram:"];

    private static readonly string[] SecretFragments = ["APIKEY", "BOTTOKEN", "HMACKEY", "SECRET", "PASSWORD", "TOKEN"];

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

        var configurationName = HostConfigurationPrefixes
            .Where(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(prefix => name[prefix.Length..])
            .FirstOrDefault();
        return MatchesRule(name) || (configurationName is not null && MatchesRule(configurationName));
    }

    private static bool MatchesRule(string name)
    {
        if (SecretNames.Any(secret => string.Equals(name, secret, StringComparison.OrdinalIgnoreCase))
            || SecretPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var compact = name.Replace("_", string.Empty, StringComparison.Ordinal).Replace(":", string.Empty, StringComparison.Ordinal);
        return SecretFragments.Any(fragment => compact.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }
}
