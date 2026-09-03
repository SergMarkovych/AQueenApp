using System.Security.Cryptography;
using System.Text.Json;
using AQueen.Types.Serialization;

namespace AQueen.Types.Ledger;

// AB#560: content-hash for tamper-evident ledger entries. The hash is computed
// over the entry with ContentHash itself nulled, so Stamp then Verify is stable
// and a hashed entry never includes its own digest in the digest.
public static class LedgerEntryHash
{
    public static string Compute(ExecutionLedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // AB#754: exclude the two hash-chain fields as well, so a stamped ContentHash
        // is stable whether or not the entry is later chained (Stamp runs before the
        // chain is applied, and a chained entry must still Verify against this digest).
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            entry with { ContentHash = null, PrevHash = null, EntryHmac = null }, AQueenJson.Options);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static ExecutionLedgerEntry Stamp(ExecutionLedgerEntry entry)
        => (entry ?? throw new ArgumentNullException(nameof(entry))) with { ContentHash = Compute(entry) };

    // True only when a hash is present and matches. A pre-AB#560 entry (null hash)
    // returns false — use ContentHash is null to distinguish unverifiable from tampered.
    public static bool Verify(ExecutionLedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.ContentHash is { } h && string.Equals(h, Compute(entry), StringComparison.Ordinal);
    }
}
