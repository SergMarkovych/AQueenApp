namespace A09_UrlBuilder;

public static class QueryEncoder
{
    public static string Encode(string value)
    {
        return Uri.EscapeDataString(value);
    }

    public static string Pair(string key, string value)
    {
        return $"{Encode(key)}={Encode(value)}";
    }
}
