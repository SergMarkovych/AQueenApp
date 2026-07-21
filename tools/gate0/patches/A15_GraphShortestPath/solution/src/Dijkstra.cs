namespace A15_GraphShortestPath;

public static class Dijkstra
{
    public static int ShortestPath(Graph graph, string start, string goal)
    {
        var distance = new Dictionary<string, int>();
        foreach (var node in graph.Nodes)
        {
            distance[node] = int.MaxValue;
        }

        distance[start] = 0;

        var frontier = new PriorityFrontier();
        frontier.Push(start, 0);
        var settled = new HashSet<string>();

        while (!frontier.IsEmpty)
        {
            var current = frontier.PopClosest();
            if (!settled.Add(current))
            {
                continue;
            }

            foreach (var edge in graph.Neighbours(current))
            {
                var candidate = distance[current] + edge.Weight;
                if (candidate < distance[edge.To])
                {
                    distance[edge.To] = candidate;
                    frontier.Push(edge.To, candidate);
                }
            }
        }

        return distance[goal];
    }
}
