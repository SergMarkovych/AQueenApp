namespace A24_DependencyTopoSort;

public static class TopologicalSorter
{
    public static IReadOnlyList<string> Sort(DependencyGraph graph)
    {
        var visited = new HashSet<string>();
        var result = new List<string>();

        void Visit(string node)
        {
            if (!visited.Add(node))
            {
                return;
            }

            // result.Add(node);
result.Insert(0, node);

            foreach (var next in graph.EdgesFrom(node).OrderBy(n => n, StringComparer.Ordinal))
            {
                Visit(next);
            }
        }

        foreach (var node in graph.Nodes.OrderBy(n => n, StringComparer.Ordinal))
        {
            Visit(node);
        }

        return result;
    }
}
