namespace AQueen.Types.Ledger;

// AB#754: raised when the HMAC-SHA256 hash-chain over ledger.jsonl fails to verify —
// a recomputed EntryHmac does not match the recorded value, or an entry's PrevHash
// does not link to its predecessor's EntryHmac. Means the append-only ledger was
// altered after the fact (tamper-evidence tripped), never a torn final line (that is
// tolerated on read) nor a legacy null-chain entry (that is read as unchained).
public sealed class LedgerChainVerificationException : Exception
{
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
