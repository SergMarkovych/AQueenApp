using System.Security.Cryptography;
using System.Text;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#832: outcome.json's signature is computed by the ledger signer, so it shares its key
// source and its lazy, fail-closed key resolution (no second secret, no new policy). The
// MAC input is "aqueen-outcome-v1\n<runId>\n" followed by the exact outcome.json bytes:
// the run id stops a signed outcome being moved into another run's directory, and the
// domain prefix keeps it from ever equalling a ledger link or the light-lane sample MAC.
public sealed class HmacOutcomeSigner(ILedgerChainSigner ledgerSigner) : IOutcomeSigner
{
    private const string Domain = "aqueen-outcome-v1";

    private readonly ILedgerChainSigner _ledgerSigner = ledgerSigner ?? throw new ArgumentNullException(nameof(ledgerSigner));

    public Task<string> SignAsync(Ulid runId, ReadOnlyMemory<byte> outcomeJson, CancellationToken ct)
        => _ledgerSigner.SignAsync(Domain + "\n" + runId.Value + "\n", outcomeJson, ct);

    public async Task<bool> VerifyAsync(Ulid runId, ReadOnlyMemory<byte> outcomeJson, string signature, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(signature))
        {
            return false;
        }

        var expected = await SignAsync(runId, outcomeJson, ct).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(signature));
    }
}
