namespace B09_Slugify;

public static class Slug
{
    public static string Slugify(string text)
    {
        return text.ToLowerInvariant();
    }
}
