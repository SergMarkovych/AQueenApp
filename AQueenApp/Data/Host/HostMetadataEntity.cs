namespace AQueen.App.Data.Host
{
    // AB#888: one write-once fact the host records about itself (e.g. when this build first
    // started), keyed by name. The database is the trusted store: run code cannot write it.
    // WrittenAtUtc is a UTC DateTime, as InboxReceipt's timestamp is, for SQLite translation.
    public class HostMetadataEntity
    {
        public const int MaxKeyLength = 100;

        public const int MaxValueLength = 200;

        public string Key { get; set; }

        public string Value { get; set; }

        public DateTime WrittenAtUtc { get; set; }
    }
}
