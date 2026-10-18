namespace A23_JsonPathResolver;

public readonly record struct PathSegment(string Name, int? Index);

public static class PathParser
{
    public static IReadOnlyList<PathSegment> Parse(string path)
    {
        var segments = new List<PathSegment>();
        foreach (var raw in path.Split('.'))
        {
            if (raw.Length == 0)
            {
                continue;
            }

            var bracket = raw.IndexOf('[');
            if (bracket >= 0 && raw.EndsWith(']'))
            {
                var name = raw[..bracket];
                var inner = raw[(bracket + 1)..^1];
                segments.Add(new PathSegment(name, int.Parse(inner)));
            }
            else
            {
                segments.Add(new PathSegment(raw, null));
            }
        }

        return segments;
    }
}
