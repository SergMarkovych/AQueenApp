using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#849: signs the hash-chained activity journal (journal.jsonl). Each line's mac covers the
// run id, its seq, the previous line's mac, its kind and key, and its payload, so a line cannot
// be forged, edited, reordered or moved into another run. Keyed by the ledger key: no second
// secret, and the same fail-closed behaviour when the key is not configured.
public interface IJournalSigner
{
    // The prevMac of a journal's first line.
    string GenesisMac { get; }

    // Lowercase hex. Throws when no key is configured, as the ledger signer does.
    Task<string> SignAsync(Ulid runId, long seq, string prevMac, string kind, string key, ReadOnlyMemory<byte> payload, CancellationToken ct);

    // Constant-time compare against SignAsync's value. Throws when no key is configured.
    Task<bool> VerifyAsync(Ulid runId, long seq, string prevMac, string kind, string key, ReadOnlyMemory<byte> payload, string mac, CancellationToken ct);
}
