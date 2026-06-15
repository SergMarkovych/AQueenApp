namespace A09_UrlBuilder.Tests;

public class UrlBuilderTests
{
    [Fact]
    public void BuildsEncodedQueryStringWithQuestionMarkSeparator()
    {
        var url = new UrlBuilder("https://api.example.com/search")
            .Add("q", "red shoes")
            .Add("page", "2")
            .Build();

        Assert.Equal("https://api.example.com/search?q=red%20shoes&page=2", url);
    }
}
