namespace C01_SagaRollback;

public sealed class Ledger
{
    private readonly HashSet<string> _entries = new();

    public void Add(string key) => _entries.Add(key);

    public void Remove(string key) => _entries.Remove(key);

    public bool Contains(string key) => _entries.Contains(key);

    public int Count => _entries.Count;

    public void Clear() => _entries.Clear();
}
