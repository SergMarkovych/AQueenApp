using AQueen.App.Engine.Persistence;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.ModelGateway;

// ADR-0024 D3: host-only secrets (the ledger HMAC key) resolve from the host-only store
// first. The environment variable stays as a fallback for tests and CI, and is REFUSED
// when GovernanceLanes:RunCodeIsolationAttested is set: in strict mode the key never comes
// from an environment variable. Every other secret (the model API key) still comes from the
// environment, unchanged.
public sealed class HostSecretProvider : ISecretProvider
{
    internal const string MigrationCommand = "scripts/migrate-ledger-key.ps1";

    private static readonly string[] HostOnlyNames = [HmacLedgerChainSigner.KeyName];

    private readonly IHostSecretStore _store;
    private readonly bool _refuseEnvironment;
    private readonly ISecretProvider _environment;

    public HostSecretProvider(IHostSecretStore store, IOptions<GovernanceLaneOptions> lanes)
        : this(store, (lanes ?? throw new ArgumentNullException(nameof(lanes))).Value.RunCodeIsolationAttested, new EnvVarSecretProvider())
    {
    }

    internal HostSecretProvider(IHostSecretStore store, bool refuseEnvironment, ISecretProvider environment)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(environment);
        _store = store;
        _refuseEnvironment = refuseEnvironment;
        _environment = environment;
    }

    internal static bool IsHostOnly(string name) => Array.IndexOf(HostOnlyNames, name) >= 0;

    public async Task<string> GetSecretAsync(string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ct.ThrowIfCancellationRequested();

        if (IsHostOnly(name))
        {
            var stored = await _store.ReadAsync(name, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(stored))
            {
                return stored;
            }

            if (_refuseEnvironment)
            {
                throw new InvalidOperationException(
                    $"Secret '{name}' is not in the host-only store ({_store.Location}), and "
                    + $"{GovernanceLaneOptions.SectionName}:{nameof(GovernanceLaneOptions.RunCodeIsolationAttested)}=true refuses the "
                    + $"environment-variable fallback. Move the key into the store with {MigrationCommand} (ADR-0024 D3).");
            }
        }

        return await _environment.GetSecretAsync(name, ct).ConfigureAwait(false);
    }
}
