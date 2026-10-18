namespace B08_Base64Roundtrip;

public static class Base64Codec
{
    public static string Encode(string text)
    {
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
    }

    public static string Decode(string encoded)
    {
        return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
    }
}
