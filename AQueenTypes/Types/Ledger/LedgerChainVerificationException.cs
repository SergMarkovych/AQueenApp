namespace AQueen.Types.Ledger;

// AB#754: raised when the HMAC-SHA256 hash-chain over ledger.jsonl fails to verify —
// a recomputed EntryHmac does not match the recorded value, or an entry's PrevHash
// does not link to its predecessor's EntryHmac. Means the append-only ledger was
// altered after the fact (tamper-evidence tripped), never a torn final line (that is
// tolerated on read) nor a legacy null-chain entry (that is read as unchained).
public sealed class LedgerChainVerificationException : Exception
{
    // AB#888: the chain is in the run-independent format written before AB#888, which a trusted
    // read refuses: nothing in it shows it was written for this run.
    public bool LegacyUnbound { get; init; }

    public LedgerChainVerificationException(string message)
        : base(message)
    {
    }

    public LedgerChainVerificationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public LedgerChainVerificationException()
    {
    }
}
