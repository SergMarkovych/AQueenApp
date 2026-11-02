using System.Collections.Concurrent;

namespace AQueen.App.Data.Host
{
    // AB#888: in-memory host metadata for tests, with the EF store's write-once semantics.
    public sealed class InMemoryHostMetadataStore : IHostMetadataStore
    {
        private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

        public string GetOrAdd(string key, string value)
        {
            ArgumentException.ThrowIfNullOrEmpty(key);
            ArgumentException.ThrowIfNullOrEmpty(value);
            return _values.GetOrAdd(key, value);
        }
    }
}
