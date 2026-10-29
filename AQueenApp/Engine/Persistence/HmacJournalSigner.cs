using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#849: journal lines are signed by the ledger signer, like outcome.json (AB#832), so they
// share its key source and its lazy, fail-closed key resolution. The MAC input is the frame
// "aqueen-journal-v1\n<runId>\n<seq>\n" followed by the length-prefixed prevMac, kind and key,
// then the payload bytes. The domain prefix keeps a journal mac from ever equalling a ledger
// link, an outcome signature or the light-lane sample MAC; the length prefixes keep a kind or
// key that contains a newline from shifting bytes into the next field.
public sealed class HmacJournalSigner(ILedgerChainSigner ledgerSigner) : IJournalSigner
{
    private const string Domain = "aqueen-journal-v1";

    private readonly ILedgerChainSigner _ledgerSigner = ledgerSigner ?? throw new ArgumentNullException(nameof(ledgerSigner));

    public string GenesisMac => "aqueen-journal-genesis-v1";

    public Task<string> SignAsync(Ulid runId, long seq, string prevMac, string kind, string key, ReadOnlyMemory<byte> payload, CancellationToken ct)
        => _ledgerSigner.SignAsync(Frame(runId, seq, prevMac, kind, key), payload, ct);

    public async Task<bool> VerifyAsync(
        Ulid runId, long seq, string prevMac, string kind, string key, ReadOnlyMemory<byte> payload, string mac, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(mac))
        {
            return false;
        }

        var expected = await SignAsync(runId, seq, prevMac, kind, key, payload, ct).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(mac));
    }

    private static string Frame(Ulid runId, long seq, string prevMac, string kind, string key)
    {
        ArgumentNullException.ThrowIfNull(prevMac);
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(key);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Domain}\n{runId.Value}\n{seq}\n{prevMac.Length}:{prevMac}\n{kind.Length}:{kind}\n{key.Length}:{key}\n");
    }
}
