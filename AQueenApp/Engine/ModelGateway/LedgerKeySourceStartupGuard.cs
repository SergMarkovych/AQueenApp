using AQueen.App.Engine.Persistence;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.ModelGateway;

// ADR-0024 D3: says at startup where the ledger HMAC key comes from. With
// GovernanceLanes:RunCodeIsolationAttested=true the key must be in the host-only store and
// must NOT be in the host's environment, nor persisted in the User or Machine scope (a host
// started from a shell older than the HKCU value has a clean process environment while HKCU
// still hands the key to every new process); any failure stops startup. Otherwise an
// environment-sourced key still works, with a warning to migrate. Registered before every
// hosted service that reads the key. Checks presence only; it never decrypts the key.
public sealed class LedgerKeySourceStartupGuard : IHostedService
{
    private readonly IHostSecretStore _store;
    private readonly bool _attested;
    private readonly Func<string, string> _environment;
    private readonly IUserEnvironmentVariables _persisted;
    private readonly ILogger<LedgerKeySourceStartupGuard> _logger;

    public LedgerKeySourceStartupGuard(
        IHostSecretStore store, IOptions<GovernanceLaneOptions> lanes, IUserEnvironmentVariables persisted, ILogger<LedgerKeySourceStartupGuard> logger)
        : this(store, (lanes ?? throw new ArgumentNullException(nameof(lanes))).Value.RunCodeIsolationAttested, Environment.GetEnvironmentVariable, persisted, logger)
    {
    }

    internal LedgerKeySourceStartupGuard(
        IHostSecretStore store, bool attested, Func<string, string> environment, IUserEnvironmentVariables persisted, ILogger<LedgerKeySourceStartupGuard> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(persisted);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _attested = attested;
        _environment = environment;
        _persisted = persisted;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        const string Name = HmacLedgerChainSigner.KeyName;
        var inStore = _store.Contains(Name);
        var inEnvironment = !string.IsNullOrEmpty(_environment(Name));
        var attestation = $"{GovernanceLaneOptions.SectionName}:{nameof(GovernanceLaneOptions.RunCodeIsolationAttested)}=true";

        if (_attested)
        {
            if (inEnvironment)
            {
                throw new InvalidOperationException(
                    $"{attestation} refuses the ledger HMAC key '{Name}' in the host's environment: in strict mode the key "
                    + $"lives only in the host-only store. Run {HostSecretProvider.MigrationCommand}, and do not inject the variable "
                    + "(ADR-0024 D3).");
            }

            // Read only in strict mode, so an unattested host never touches HKCU / HKLM.
            var persistedScope = !string.IsNullOrEmpty(_persisted.Get(Name)) ? "User"
                : !string.IsNullOrEmpty(_persisted.GetMachine(Name)) ? "Machine"
                : null;
            if (persistedScope is not null)
            {
                throw new InvalidOperationException(
                    $"{attestation} refuses the ledger HMAC key '{Name}' persisted in the {persistedScope} environment scope, which "
                    + $"hands it to every new process. Run {HostSecretProvider.MigrationCommand} to delete the User variable "
                    + "(remove a Machine variable by hand, as an administrator) (ADR-0024 D3).");
            }

            if (!inStore)
            {
                throw new InvalidOperationException(
                    $"{attestation} needs the ledger HMAC key '{Name}' in the host-only store ({_store.Location}). "
                    + $"Run {HostSecretProvider.MigrationCommand} (ADR-0024 D3).");
            }

            _logger.LogInformation("Ledger HMAC key: host-only store at {Location} (strict).", _store.Location);
            return Task.CompletedTask;
        }

        if (inStore && inEnvironment)
        {
            _logger.LogWarning(
                "Ledger HMAC key: read from the host-only store at {Location}, but {Name} is still set in the environment, where "
                + "every process the owner runs can read it. Run {Command} to delete the User variable.",
                _store.Location, Name, HostSecretProvider.MigrationCommand);
        }
        else if (inEnvironment)
        {
            _logger.LogWarning(
                "Ledger HMAC key: read from the {Name} environment variable, where every process the owner runs can read it. "
                + "Run {Command} to move it into the host-only store (ADR-0024 D3).",
                Name, HostSecretProvider.MigrationCommand);
        }
        else if (inStore)
        {
            _logger.LogInformation("Ledger HMAC key: host-only store at {Location}.", _store.Location);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
