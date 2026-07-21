namespace B09_Slugify;

public static class Slug
{
    public static string Slugify(string text)
    {
        // Lowercase + naive space->hyphen: green on the trivial rows, red on
        // punctuation, multi-space collapse, diacritics and trim.
        return text.ToLowerInvariant().Replace(' ', '-');
    }
}
