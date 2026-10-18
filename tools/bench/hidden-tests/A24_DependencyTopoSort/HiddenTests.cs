namespace A24_DependencyTopoSort.HiddenTests;

public class TopologicalSorterHiddenTests
{
    private static void AssertValidOrder(DependencyGraph graph, IReadOnlyList<string> order, (string Dependent, string Dependency)[] edges)
    {
        Assert.Equal(graph.Nodes.Count, order.Count);
        Assert.Equal(order.Count, order.Distinct().Count());
        foreach (var node in graph.Nodes)
        {
            Assert.Contains(node, order);
        }

        foreach (var (dependent, dependency) in edges)
        {
            Assert.True(
                IndexOf(order, dependency) < IndexOf(order, dependent),
                $"'{dependency}' must come before '{dependent}' in [{string.Join(", ", order)}]");
        }
    }

    private static int IndexOf(IReadOnlyList<string> order, string node)
    {
        for (var i = 0; i < order.Count; i++)
        {
            if (order[i] == node)
            {
                return i;
            }
        }

        return -1;
    }

    private static (DependencyGraph Graph, (string, string)[] Edges) Build(params (string Dependent, string Dependency)[] edges)
    {
        var graph = new DependencyGraph();
        foreach (var (dependent, dependency) in edges)
        {
            graph.AddDependency(dependent, dependency);
        }

        return (graph, edges);
    }

    [Fact]
    public void ChainWhoseNamesSortOppositeToDependencyOrder()
    {
        var (graph, _) = Build(("c", "b"), ("b", "a"));

        Assert.Equal(new[] { "a", "b", "c" }, TopologicalSorter.Sort(graph));
    }

    [Fact]
    public void DependencyIsReachableFromItsDependent()
    {
        var graph = new DependencyGraph();
        graph.AddDependency("app", "lib");

        Assert.Contains("lib", graph.EdgesFrom("app"));
        Assert.Empty(graph.EdgesFrom("lib"));
    }

    [Fact]
    public void DiamondPlacesSharedDependencyFirst()
    {
        var (graph, edges) = Build(("app", "lib1"), ("app", "lib2"), ("lib1", "core"), ("lib2", "core"));

        var order = TopologicalSorter.Sort(graph);

        AssertValidOrder(graph, order, edges);
        Assert.Equal("core", order[0]);
        Assert.Equal("app", order[^1]);
    }

    [Fact]
    public void MixedNamesRespectEveryEdge()
    {
        var (graph, edges) = Build(("alpha", "zeta"), ("zeta", "mu"), ("beta", "mu"), ("alpha", "beta"));

        AssertValidOrder(graph, TopologicalSorter.Sort(graph), edges);
    }

    [Fact]
    public void IsolatedNodesAreIncluded()
    {
        var (graph, edges) = Build(("y", "x"));
        graph.AddNode("solo");

        var order = TopologicalSorter.Sort(graph);

        AssertValidOrder(graph, order, edges);
        Assert.Contains("solo", order);
    }
}
