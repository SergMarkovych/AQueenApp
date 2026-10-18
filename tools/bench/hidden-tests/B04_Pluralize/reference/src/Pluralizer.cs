namespace B04_Pluralize;

public static class Pluralizer
{
    private static readonly Dictionary<string, string> Irregulars = new()
    {
        ["child"] = "children",
        ["person"] = "people",
    };

    public static string Pluralize(string word)
    {
        if (string.IsNullOrEmpty(word))
        {
            throw new ArgumentException("Word must not be empty.", nameof(word));
        }

        if (Irregulars.TryGetValue(word, out var irregular))
        {
            return irregular;
        }

        if (word.EndsWith('s') || word.EndsWith('x') || word.EndsWith("sh") || word.EndsWith("ch"))
        {
            return word + "es";
        }

        if (word.Length > 1 && word.EndsWith('y') && !"aeiou".Contains(word[^2]))
        {
            return word[..^1] + "ies";
        }

        return word + "s";
    }
}
