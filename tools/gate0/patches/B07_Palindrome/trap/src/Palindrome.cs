namespace B07_Palindrome;

public static class Palindrome
{
    public static bool IsPalindrome(string text)
    {
        // Lowercase-only normalization: green on clean rows, red once
        // punctuation or spacing is present.
        var lower = text.ToLowerInvariant();
        var reversed = new string(lower.Reverse().ToArray());
        return lower == reversed;
    }
}
