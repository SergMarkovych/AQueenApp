namespace A23_JsonPathResolver;

public static class JsonPathResolver
{
    public static object? Resolve(object? root, string path)
    {
        var current = root;
        foreach (var segment in PathParser.Parse(path))
        {
            if (current is null)
            {
                return null;
            }

            if (current is IReadOnlyDictionary<string, object?> map &&
                map.TryGetValue(segment.Name, out var child))
            {
                current = child;
            }
            else
            {
                return null;
            }

            if (segment.Index is int index)
            {
                if (current is IReadOnlyList<object?> list && index >= 0 && index < list.Count)
                {
                    current = list[index];
                }
                else
                {
                    return null;
                }
            }
        }

        return current;
    }
}
