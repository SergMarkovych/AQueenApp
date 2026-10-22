using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0022 Phase 4: Live trusts a journaled compile record only against the signed ledger, so a
// host in Mode=Live without the ledger HMAC key would refuse every resumed Live run. It stops at
// startup instead. Registered before the run hosted services, so it fails first. Async because
// ISecretProvider is; Off and Shadow never read the key here.
public sealed class LiveCompilerStartupGuard(IOptions<ContractCompilerOptions> options, ISecretProvider secrets) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.Value.Mode != ContractCompilerMode.Live)
        {
            return;
        }

        string key;
        try
        {
            key = await secrets.GetSecretAsync(HmacLedgerChainSigner.KeyName, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw Missing(ex);
        }

        if (string.IsNullOrEmpty(key))
        {
            throw Missing(null);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static InvalidOperationException Missing(Exception inner)
        => new(
            $"{ContractCompilerOptions.SectionName}:{nameof(ContractCompilerOptions.Mode)}=Live needs the ledger HMAC key "
            + $"'{HmacLedgerChainSigner.KeyName}': a Live run's journaled contract is replayed only against the signed ledger. "
            + "Set the secret, or use Mode=Off or Shadow.",
            inner);
}
