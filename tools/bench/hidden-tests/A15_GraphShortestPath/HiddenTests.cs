namespace A15_GraphShortestPath.HiddenTests;

public class DijkstraHiddenTests
{
    private static Graph Classic()
    {
        var graph = new Graph();
        graph.AddEdge("A", "B", 7);
        graph.AddEdge("A", "C", 9);
        graph.AddEdge("A", "F", 14);
        graph.AddEdge("B", "C", 10);
        graph.AddEdge("B", "D", 15);
        graph.AddEdge("C", "D", 11);
        graph.AddEdge("C", "F", 2);
        graph.AddEdge("D", "E", 6);
        graph.AddEdge("F", "E", 9);
        return graph;
    }

    [Theory]
    [InlineData("A", "B", 7)]
    [InlineData("A", "C", 9)]
    [InlineData("A", "D", 20)]
    [InlineData("A", "E", 20)]
    [InlineData("A", "F", 11)]
    [InlineData("B", "E", 21)]
    public void FindsShortestDistancesInLargerGraph(string from, string to, int expected)
    {
        Assert.Equal(expected, Dijkstra.ShortestPath(Classic(), from, to));
    }

    [Fact]
    public void DistanceToSelfIsZero()
    {
        Assert.Equal(0, Dijkstra.ShortestPath(Classic(), "C", "C"));
    }

    [Fact]
    public void PrefersCheaperDetourOverDirectEdge()
    {
        var graph = new Graph();
        graph.AddEdge("S", "T", 10);
        graph.AddEdge("S", "M", 3);
        graph.AddEdge("M", "T", 4);

        Assert.Equal(7, Dijkstra.ShortestPath(graph, "S", "T"));
    }

    [Fact]
    public void FrontierPopsClosestFirst()
    {
        var frontier = new PriorityFrontier();
        frontier.Push("x", 5);
        frontier.Push("y", 1);
        frontier.Push("z", 3);

        Assert.Equal("y", frontier.PopClosest());
        Assert.Equal("z", frontier.PopClosest());
        Assert.Equal("x", frontier.PopClosest());
        Assert.True(frontier.IsEmpty);
    }
}
