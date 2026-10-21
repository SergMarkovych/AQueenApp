namespace AQueen.App.Data.Runs
{
    // The inbound message kinds a receipt is kept for. AQueen's own enum, so the stored
    // value does not follow renames in the Comms contract.
    public enum InboxReceiptKind
    {
        Goal,
        Answer,
        Control,
    }

    public sealed record InboxReceipt(Guid MessageId, InboxReceiptKind Kind, string RunId, DateTimeOffset ProcessedAt);

    // ADR-0021 D2: receipts for inbound Comms messages. Comms acknowledges by eviction and
    // AQueen restarts from cursor "", so the last batch is delivered again after a
    // restart; a message whose id has a receipt is skipped. A Goal's receipt is written by
    // IRunIndex.Register in the run insert's transaction, not here.
    public interface IInboxReceiptStore
    {
        bool Exists(Guid messageId);

        // Writes the receipt. False when the message already has one. The primary key
        // decides, so of two concurrent deliveries of one message exactly one records it.
        bool TryRecord(Guid messageId, InboxReceiptKind kind, string runId);

        // Fills in the run of a receipt written before its message was resolved (an
        // answer). No-op when the receipt is missing.
        void SetRunId(Guid messageId, string runId);

        // Null when the message has no receipt.
        InboxReceipt Get(Guid messageId);

        // Deletes the receipts processed more than `retention` ago; returns how many.
        int Prune(TimeSpan retention);
    }

    // The inbound message already has a receipt: a replay or a concurrent duplicate.
    public sealed class DuplicateInboundMessageException : Exception
    {
        public DuplicateInboundMessageException(Guid messageId, Exception innerException = null)
            : base($"Inbound message {messageId} has already been processed.", innerException)
        {
            MessageId = messageId;
        }

        public Guid MessageId { get; }
    }
}
