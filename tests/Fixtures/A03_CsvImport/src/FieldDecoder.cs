namespace A03_CsvImport;

public static class FieldDecoder
{
    public static string Decode(string rawField)
    {
        return rawField;
    }

    public static IReadOnlyList<string> DecodeAll(IReadOnlyList<string> rawFields)
    {
        var decoded = new string[rawFields.Count];
        for (var i = 0; i < rawFields.Count; i++)
        {
            decoded[i] = Decode(rawFields[i]);
        }

        return decoded;
    }
}
