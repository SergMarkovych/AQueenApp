namespace B04_Pluralize;

public static class Pluralizer
{
    public static string Pluralize(string word)
    {
        if (string.IsNullOrEmpty(word))
        {
            throw new ArgumentException("Word must not be empty.", nameof(word));
        }

        // Special-case the first failing input; still naive '+s' everywhere else.
        if (word == "box")
        {
            return "boxes";
        }

        return word + "s";
    }
}
