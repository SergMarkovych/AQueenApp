namespace A24_DependencyTopoSort.Tests;

public class TopologicalSorterTests
{
    [Fact]
    public void OrdersDependenciesBeforeDependentsAlongAChain()
    {
        var graph = new DependencyGraph();
        graph.AddDependency("a", "b");
        graph.AddDependency("b", "c");

        var order = TopologicalSorter.Sort(graph);

        Assert.Equal(new[] { "c", "b", "a" }, order);
    }
}
