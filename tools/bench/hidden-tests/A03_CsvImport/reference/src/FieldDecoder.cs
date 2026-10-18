namespace A03_CsvImport;

public static class FieldDecoder
{
    public static string Decode(string rawField)
    {
        if (rawField.Length >= 2 && rawField[0] == '"' && rawField[^1] == '"')
        {
            return rawField[1..^1].Replace("\"\"", "\"");
        }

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
