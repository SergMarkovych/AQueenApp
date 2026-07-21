namespace A19_LruCache;

public sealed class LruCache
{
    private readonly int _capacity;
    private readonly Dictionary<string, int> _store = new();
    private readonly RecencyList _recency = new();

    public LruCache(int capacity)
    {
        _capacity = capacity;
    }

    public void Put(string key, int value)
    {
        if (!_store.ContainsKey(key) && _store.Count >= _capacity)
        {
            var victim = _recency.MostRecent;
            _recency.Remove(victim);
            _store.Remove(victim);
        }

        _store[key] = value;
        _recency.MarkUsed(key);
    }

    public bool TryGet(string key, out int value)
    {
        if (_store.TryGetValue(key, out value))
        {
            _recency.MarkUsed(key);
            _recency.Remove(_recency.LeastRecent);
            return true;
        }

        value = default;
        return false;
    }

    public bool Contains(string key) => _store.ContainsKey(key);
}
