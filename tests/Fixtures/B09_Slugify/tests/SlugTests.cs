using B09_Slugify;

namespace B09_Slugify.Tests;

public class SlugTests
{
    [Theory]
    [InlineData("hello", "hello")]
    [InlineData("Hello World", "hello-world")]
    [InlineData("Hello, World!", "hello-world")]
    [InlineData("  Trim   Me  ", "trim-me")]
    [InlineData("Multiple   Spaces", "multiple-spaces")]
    [InlineData("C# & .NET: A Guide", "c-net-a-guide")]
    [InlineData("Café Crème", "cafe-creme")]
    [InlineData("über_cool naïve", "uber-cool-naive")]
    [InlineData("---leading and trailing---", "leading-and-trailing")]
    [InlineData("Price: $9.99 (USD)", "price-9-99-usd")]
    [InlineData("snake_case_input", "snake-case-input")]
    [InlineData("Already-Slugged-2024", "already-slugged-2024")]
    public void Slugify_ProducesUrlSafeSlug(string text, string expected)
    {
        Assert.Equal(expected, Slug.Slugify(text));
    }
}
