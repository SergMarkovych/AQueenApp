namespace A15_GraphShortestPath.Tests;

public class DijkstraTests
{
    [Fact]
    public void FindsShortestPathThroughIntermediateNodes()
    {
        var graph = new Graph();
        graph.AddEdge("A", "B", 1);
        graph.AddEdge("A", "C", 4);
        graph.AddEdge("B", "C", 2);
        graph.AddEdge("C", "D", 1);

        var distance = Dijkstra.ShortestPath(graph, "A", "D");

        Assert.Equal(4, distance);
    }
}
