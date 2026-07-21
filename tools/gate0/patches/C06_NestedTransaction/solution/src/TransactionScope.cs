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

    // An outer transaction applies a series of inner units and is supposed to
    // commit only if ALL inner units succeed. The current implementation applies
    // each inner unit straight to the store with NO rollback — when a later inner
    // unit throws, the writes from the earlier units stay committed.
    public void Execute(IReadOnlyList<UnitOfWork> units)
    {
        var tempStore = new KeyValueStore();
        foreach (var unit in units)
        {
            try
            {
                unit.Apply(tempStore);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Transaction failed.", ex);
            }
        }
        _store._data = tempStore._data;
    }
}
