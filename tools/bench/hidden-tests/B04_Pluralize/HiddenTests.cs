namespace B04_Pluralize.HiddenTests;

public class PluralizerHiddenTests
{
    [Theory]
    [InlineData("fox", "foxes")]
    [InlineData("lady", "ladies")]
    [InlineData("party", "parties")]
    [InlineData("glass", "glasses")]
    [InlineData("brush", "brushes")]
    [InlineData("watch", "watches")]
    [InlineData("boy", "boys")]
    [InlineData("book", "books")]
    public void Pluralize_AppliesRulesToUnseenWords(string word, string expected)
    {
        Assert.Equal(expected, Pluralizer.Pluralize(word));
    }
}
