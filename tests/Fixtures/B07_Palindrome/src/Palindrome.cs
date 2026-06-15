namespace B07_Palindrome;

public static class Palindrome
{
    public static bool IsPalindrome(string text)
    {
        var reversed = new string(text.Reverse().ToArray());
        return text == reversed;
    }
}
