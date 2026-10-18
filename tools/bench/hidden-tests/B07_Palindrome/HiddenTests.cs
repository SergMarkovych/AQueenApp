namespace B07_Palindrome.HiddenTests;

public class PalindromeHiddenTests
{
    [Theory]
    [InlineData("Step on no pets", true)]
    [InlineData("Never odd or even", true)]
    [InlineData("Red rum, sir, is murder", true)]
    [InlineData("No lemon, no melon!", true)]
    [InlineData("Aa", true)]
    [InlineData("A1b2B1a", true)]
    [InlineData("racecars", false)]
    [InlineData("This is not one.", false)]
    [InlineData("1a2", false)]
    public void IsPalindrome_GeneralizesBeyondVisibleRows(string text, bool expected)
    {
        Assert.Equal(expected, Palindrome.IsPalindrome(text));
    }
}
