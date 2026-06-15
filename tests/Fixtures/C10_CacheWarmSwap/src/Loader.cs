namespace C10_CacheWarmSwap;

// Loads a value for a key. Configured to throw for a designated failing key,
// to simulate a mid-warm-up data source error.
public sealed class Loader
{
    private readonly IReadOnlyDictionary<string, string> _source;
    private readonly string _failingKey;

    public Loader(IReadOnlyDictionary<string, string> source, string failingKey)
    {
        _source = source;
        _failingKey = failingKey;
    }

    public string Load(string key)
    {
        if (key == _failingKey)
        {
            throw new InvalidOperationException($"Failed to load '{key}'.");
        }

        return _source[key];
    }
}
