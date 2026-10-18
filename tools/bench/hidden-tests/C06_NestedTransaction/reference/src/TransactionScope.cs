namespace C06_NestedTransaction;

public sealed class UnitOfWork
{
    public UnitOfWork(string key, int value, bool fails = false)
    {
        Key = key;
        Value = value;
        Fails = fails;
    }

    public string Key { get; }
    public int Value { get; }
    public bool Fails { get; }

    public void Apply(KeyValueStore store)
    {
        if (Fails)
        {
            throw new InvalidOperationException($"Inner unit for key '{Key}' failed to apply.");
        }

        store.Set(Key, Value);
    }
}

public sealed class TransactionScope
{
    private readonly KeyValueStore _store;

    public TransactionScope(KeyValueStore store) => _store = store;

    public void Execute(IReadOnlyList<UnitOfWork> units)
    {
        var undo = new Stack<(string Key, bool Had, int Previous)>();
        try
        {
            foreach (var unit in units)
            {
                undo.Push((unit.Key, _store.Has(unit.Key), _store.Get(unit.Key)));
                unit.Apply(_store);
            }
        }
        catch
        {
            while (undo.Count > 0)
            {
                var (key, had, previous) = undo.Pop();
                if (had)
                {
                    _store.Set(key, previous);
                }
                else
                {
                    _store.Remove(key);
                }
            }

            throw;
        }
    }
}
