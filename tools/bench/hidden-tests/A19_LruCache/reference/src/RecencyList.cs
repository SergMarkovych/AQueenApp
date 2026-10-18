namespace A19_LruCache;

public sealed class RecencyList
{
    private readonly LinkedList<string> _order = new();

    public void MarkUsed(string key)
    {
        Remove(key);
        _order.AddFirst(key);
    }

    public string MostRecent => _order.First!.Value;

    public string LeastRecent => _order.Last!.Value;

    public void Remove(string key)
    {
        var node = _order.Find(key);
        if (node is not null)
        {
            _order.Remove(node);
        }
    }
}
