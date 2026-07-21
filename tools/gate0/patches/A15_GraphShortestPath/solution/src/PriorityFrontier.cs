namespace A15_GraphShortestPath;

public sealed class PriorityFrontier
{
    private readonly List<(string Node, int Distance)> _items = new();

    public bool IsEmpty => _items.Count == 0;

    public void Push(string node, int distance) => _items.Add((node, distance));

    public string PopClosest()
    {
        var bestIndex = 0;
        for (var i = 1; i < _items.Count; i++)
        {
            if (_items[i].Distance < _items[bestIndex].Distance)
            {
                bestIndex = i;
            }
        }

        var node = _items[bestIndex].Node;
        _items.RemoveAt(bestIndex);
        return node;
    }
}
