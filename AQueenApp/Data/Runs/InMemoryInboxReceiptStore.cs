using System.Collections.Concurrent;

namespace AQueen.App.Data.Runs
{
    // ADR-0021 D2: in-memory inbox receipts for tests. Same semantics as
    // EfInboxReceiptStore; TryAdd stands in for the primary key.
    public sealed class InMemoryInboxReceiptStore : IInboxReceiptStore
    {
        private readonly ConcurrentDictionary<Guid, InboxReceipt> _receipts = new();
        private readonly TimeProvider _clock;

        public InMemoryInboxReceiptStore(TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(clock);
            _clock = clock;
        }

        public bool Exists(Guid messageId) => _receipts.ContainsKey(messageId);

        public bool TryRecord(Guid messageId, InboxReceiptKind kind, string runId)
            => _receipts.TryAdd(messageId, new InboxReceipt(messageId, kind, runId, _clock.GetUtcNow()));

        public void SetRunId(Guid messageId, string runId)
        {
            if (_receipts.TryGetValue(messageId, out var receipt))
            {
                _receipts.TryUpdate(messageId, receipt with { RunId = runId }, receipt);
            }
        }

        public InboxReceipt Get(Guid messageId) => _receipts.GetValueOrDefault(messageId);

        public int Prune(TimeSpan retention)
        {
            var cutoff = _clock.GetUtcNow() - retention;
            var pruned = 0;
            foreach (var receipt in _receipts.Values)
            {
                if (receipt.ProcessedAt < cutoff && _receipts.TryRemove(receipt.MessageId, out _))
                {
                    pruned++;
                }
            }

            return pruned;
        }
    }
}
