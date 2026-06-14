namespace B04_Pluralize.Tests;

public class PluralizerTests
{
    [Theory]
    [InlineData("cat", "cats")]
    [InlineData("dog", "dogs")]
    [InlineData("box", "boxes")]
    [InlineData("bus", "buses")]
    [InlineData("dish", "dishes")]
    [InlineData("church", "churches")]
    [InlineData("city", "cities")]
    [InlineData("baby", "babies")]
    [InlineData("day", "days")]
    [InlineData("key", "keys")]
    [InlineData("child", "children")]
    [InlineData("person", "people")]
    public void Pluralize_AppliesEnglishRules(string word, string expected)
    {
        Assert.Equal(expected, Pluralizer.Pluralize(word));
    }
}
