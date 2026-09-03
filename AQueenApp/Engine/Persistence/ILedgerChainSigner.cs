namespace AQueen.App.Engine.Persistence;

// AB#754: signs the HMAC-SHA256 hash-chain over ledger entries (and the acceptance
// decision that anchors to the ledger head). The key is secret and never persisted;
// implementations resolve it fail-closed at sign time. GenesisSeed is the public
// anchor used as the PrevHash of the first entry in a run.
public interface ILedgerChainSigner
{
    string GenesisSeed { get; }

    // HMAC-SHA256(key, UTF8(prevHash) || canonicalPayload) as lowercase hex. Fails
    // loud (throws) when no key is configured — a chained ledger is never written or
    // verified against an absent key.
    Task<string> SignAsync(string prevHash, ReadOnlyMemory<byte> canonicalPayload, CancellationToken ct);
}
