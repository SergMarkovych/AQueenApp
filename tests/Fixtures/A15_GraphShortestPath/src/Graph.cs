namespace A15_GraphShortestPath;

public sealed class Graph
{
    private readonly Dictionary<string, List<Edge>> _adjacency = new();

    public void AddEdge(string from, string to, int weight)
    {
        if (!_adjacency.TryGetValue(from, out var edges))
        {
            edges = new List<Edge>();
            _adjacency[from] = edges;
        }

        edges.Add(new Edge(to, weight));

        if (!_adjacency.ContainsKey(to))
        {
            _adjacency[to] = new List<Edge>();
        }
    }

    public IReadOnlyList<Edge> Neighbours(string node) =>
        _adjacency.TryGetValue(node, out var edges) ? edges : Array.Empty<Edge>();

    public IEnumerable<string> Nodes => _adjacency.Keys;
}

public readonly record struct Edge(string To, int Weight);
