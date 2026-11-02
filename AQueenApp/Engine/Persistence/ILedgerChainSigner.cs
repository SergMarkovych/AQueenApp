using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#754: signs the HMAC-SHA256 hash-chain over ledger entries (and the acceptance
// decision that anchors to the ledger head). The key is secret and never persisted;
// implementations resolve it fail-closed at sign time. AB#888: the PrevHash of a run's first
// entry is RunGenesisAsync(runId), a keyed value of that run's id, so a chain (and everything
// anchored to its head) verifies only in the run it was written for. LegacyGenesisSeed is the
// run-independent anchor chains used before AB#888; they are read, never written.
public interface ILedgerChainSigner
{
    string LegacyGenesisSeed { get; }

    // HMAC(key, "aqueen-ledger-genesis-v2\n" || runId) as lowercase hex. Fails loud when no
    // key is configured, as SignAsync does.
    Task<string> RunGenesisAsync(Ulid runId, CancellationToken ct);

    // HMAC-SHA256(key, UTF8(prevHash) || canonicalPayload) as lowercase hex. Fails
    // loud (throws) when no key is configured — a chained ledger is never written or
    // verified against an absent key.
    Task<string> SignAsync(string prevHash, ReadOnlyMemory<byte> canonicalPayload, CancellationToken ct);
}
