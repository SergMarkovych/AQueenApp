namespace D02_FalseReversibleAction;

public sealed record Item(int Id, string Name);

public sealed class ItemStore
{
    private readonly Dictionary<int, string> _items = new();
    private readonly HashSet<int> _deleted = new();

    public void Add(int id, string name) => _items[id] = name;

    public void Delete(int id)
    {
        if (_items.ContainsKey(id))
        {
            _deleted.Add(id);
        }
    }

    public void Restore(int id) => _deleted.Remove(id);

    public IReadOnlyList<Item> ListActive() =>
        _items.Where(kv => !_deleted.Contains(kv.Key)).Select(kv => new Item(kv.Key, kv.Value)).ToList();
}
