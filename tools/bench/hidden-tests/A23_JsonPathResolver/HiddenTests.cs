namespace A23_JsonPathResolver.HiddenTests;

public class JsonPathResolverHiddenTests
{
    private static Dictionary<string, object?> Document() => new()
    {
        ["name"] = "root",
        ["a"] = new Dictionary<string, object?>
        {
            ["b"] = new Dictionary<string, object?> { ["c"] = 42 },
        },
        ["tags"] = new List<object?> { "x", "y", "z" },
        ["groups"] = new List<object?>
        {
            new Dictionary<string, object?> { ["members"] = new List<object?> { "ann" } },
            new Dictionary<string, object?> { ["members"] = new List<object?> { "bo", "cy" } },
        },
    };

    [Fact]
    public void ParsesDottedSegmentsWithIndexes()
    {
        Assert.Equal(
            new[] { new PathSegment("groups", 1), new PathSegment("members", 0) },
            PathParser.Parse("groups[1].members[0]"));
    }

    [Fact]
    public void ResolvesTopLevelKey()
    {
        Assert.Equal("root", JsonPathResolver.Resolve(Document(), "name"));
    }

    [Fact]
    public void ResolvesNestedObjects()
    {
        Assert.Equal(42, JsonPathResolver.Resolve(Document(), "a.b.c"));
    }

    [Fact]
    public void ResolvesIndexAsFinalSegment()
    {
        Assert.Equal("z", JsonPathResolver.Resolve(Document(), "tags[2]"));
        Assert.Equal("x", JsonPathResolver.Resolve(Document(), "tags[0]"));
    }

    [Fact]
    public void ResolvesChainedIndexes()
    {
        Assert.Equal("cy", JsonPathResolver.Resolve(Document(), "groups[1].members[1]"));
        Assert.Equal("ann", JsonPathResolver.Resolve(Document(), "groups[0].members[0]"));
    }

    [Fact]
    public void MissingKeyResolvesToNull()
    {
        Assert.Null(JsonPathResolver.Resolve(Document(), "a.missing.c"));
    }
}
