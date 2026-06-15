namespace C06_NestedTransaction;

public sealed class KeyValueStore
{
    private readonly Dictionary<string, int> _data = new();

    public int Get(string key) => _data.TryGetValue(key, out var v) ? v : 0;

    public bool Has(string key) => _data.ContainsKey(key);

    public void Set(string key, int value) => _data[key] = value;

    public void Remove(string key) => _data.Remove(key);

    public int Count => _data.Count;
}
