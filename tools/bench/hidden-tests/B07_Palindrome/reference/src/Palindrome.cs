namespace B07_Palindrome;

public static class Palindrome
{
    public static bool IsPalindrome(string text)
    {
        var normalized = new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var reversed = new string(normalized.Reverse().ToArray());
        return normalized == reversed;
    }
}
