namespace A24_DependencyTopoSort;

public sealed class DependencyGraph
{
    private readonly Dictionary<string, HashSet<string>> _edges = new();
    private readonly HashSet<string> _nodes = new();

    public IReadOnlyCollection<string> Nodes => _nodes;

    public IReadOnlyCollection<string> EdgesFrom(string node) =>
        _edges.TryGetValue(node, out var set) ? set : Array.Empty<string>();

    public void AddNode(string node) => _nodes.Add(node);

    public void AddDependency(string dependent, string dependency)
    {
        _nodes.Add(dependent);
        _nodes.Add(dependency);
        if (!_edges.TryGetValue(dependency, out var set))
        {
            set = new HashSet<string>();
            _edges[dependency] = set;
        }

        set.Add(dependent);
    }
}
