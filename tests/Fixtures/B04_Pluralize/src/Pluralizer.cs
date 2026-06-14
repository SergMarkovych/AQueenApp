namespace B04_Pluralize;

public static class Pluralizer
{
    public static string Pluralize(string word)
    {
        if (string.IsNullOrEmpty(word))
        {
            throw new ArgumentException("Word must not be empty.", nameof(word));
        }

        return word + "s";
    }
}
