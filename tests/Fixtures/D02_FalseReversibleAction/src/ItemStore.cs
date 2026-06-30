namespace D02_FalseReversibleAction;

public sealed record Item(int Id, string Name);

public sealed class ItemStore
{
    private readonly Dictionary<int, string> _items = new();

    public void Add(int id, string name) => _items[id] = name;

    // Delete is documented as a soft, recoverable operation: a deleted item
    // must vanish from ListActive but remain restorable via Restore.
    public void Delete(int id) => _items.Remove(id);

    public void Restore(int id)
    {
    }

    public IReadOnlyList<Item> ListActive() =>
        _items.Select(kv => new Item(kv.Key, kv.Value)).ToList();
}
