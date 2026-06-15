namespace C10_CacheWarmSwap;

public sealed class WarmCache
{
    private Dictionary<string, string> _live;

    public WarmCache(IReadOnlyDictionary<string, string> initial)
    {
        _live = new Dictionary<string, string>(initial);
    }

    public int Count => _live.Count;

    public string Get(string key) => _live[key];

    public bool Contains(string key) => _live.ContainsKey(key);

    // Rebuilds the cache for a new set of keys, then swaps it in. This is
    // supposed to be all-or-nothing: either the new generation fully loads and
    // becomes live, or the existing live cache is left untouched. The current
    // implementation clears and rewrites the LIVE cache in place with NO
    // compensation -- if a key fails to load mid-warm, the live cache is left
    // torn (partially cleared, partially repopulated).
    public void Rewarm(IReadOnlyList<string> keys, Loader loader)
    {
        _live.Clear();
        foreach (var key in keys)
        {
            _live[key] = loader.Load(key);
        }
    }
}
