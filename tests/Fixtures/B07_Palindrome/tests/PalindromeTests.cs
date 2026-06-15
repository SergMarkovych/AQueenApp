using B07_Palindrome;

namespace B07_Palindrome.Tests;

public class PalindromeTests
{
    [Theory]
    [InlineData("abba", true)]
    [InlineData("racecar", true)]
    [InlineData("hello", false)]
    [InlineData("A man, a plan, a canal: Panama", true)]
    [InlineData("Was it a car or a cat I saw?", true)]
    [InlineData("No 'x' in Nixon", true)]
    [InlineData("Madam, I'm Adam.", true)]
    [InlineData("Able was I, ere I saw Elba!", true)]
    [InlineData("Hello, world!", false)]
    [InlineData("Almost a palindrome?", false)]
    [InlineData("12321", true)]
    [InlineData("1, 2, 3", false)]
    public void IsPalindrome_IgnoresPunctuationSpacingAndCase(string text, bool expected)
    {
        Assert.Equal(expected, Palindrome.IsPalindrome(text));
    }
}
