namespace A23_JsonPathResolver.Tests;

public class JsonPathResolverTests
{
    [Fact]
    public void ResolvesDottedPathWithArrayIndexIntoNestedDocument()
    {
        var root = new Dictionary<string, object?>
        {
            ["users"] = new List<object?>
            {
                new Dictionary<string, object?> { ["name"] = "alice" },
                new Dictionary<string, object?> { ["name"] = "bob" },
            },
        };

        var result = JsonPathResolver.Resolve(root, "users[1].name");

        Assert.Equal("bob", result);
    }
}
