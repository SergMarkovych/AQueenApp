namespace AQueen.App.Data.Runs
{
    // ADR-0021 D2: one row per processed inbound Comms message, keyed by the message id
    // Comms mints at enqueue. RunId is the run the message started or resolved to, null
    // when there was none. ProcessedAtUtc is a UTC DateTime rather than the
    // DateTimeOffset the other tables use: the retention prune compares it in SQL, and
    // SQLite only translates equality for DateTimeOffset.
    public class InboxReceiptEntity
    {
        public Guid MessageId { get; set; }

        public InboxReceiptKind Kind { get; set; }

        public string RunId { get; set; }

        public DateTime ProcessedAtUtc { get; set; }
    }
}
