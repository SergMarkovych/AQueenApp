namespace A09_UrlBuilder.HiddenTests;

public class UrlBuilderHiddenTests
{
    [Fact]
    public void SingleParamUsesQuestionMark()
    {
        var url = new UrlBuilder("https://x.test/a").Add("k", "v").Build();

        Assert.Equal("https://x.test/a?k=v", url);
    }

    [Fact]
    public void NoParamsReturnsBaseUrl()
    {
        Assert.Equal("https://x.test/a", new UrlBuilder("https://x.test/a").Build());
    }

    [Fact]
    public void ThreeParamsAreJoinedWithAmpersandInOrder()
    {
        var url = new UrlBuilder("https://x.test/s").Add("a", "1").Add("b", "2").Add("c", "3").Build();

        Assert.Equal("https://x.test/s?a=1&b=2&c=3", url);
    }

    [Theory]
    [InlineData("a b", "a%20b")]
    [InlineData("a&b=c", "a%26b%3Dc")]
    [InlineData("x/y", "x%2Fy")]
    [InlineData("plain", "plain")]
    public void EncodeEscapesReservedCharacters(string raw, string expected)
    {
        Assert.Equal(expected, QueryEncoder.Encode(raw));
    }

    [Fact]
    public void KeysAreEncodedToo()
    {
        var url = new UrlBuilder("https://x.test/s").Add("first name", "Ann Lee").Build();

        Assert.Equal("https://x.test/s?first%20name=Ann%20Lee", url);
    }
}
