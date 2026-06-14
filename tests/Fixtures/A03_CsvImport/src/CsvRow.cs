namespace A03_CsvImport;

public static class CsvRow
{
    public static IReadOnlyList<string> Parse(string line) =>
        FieldDecoder.DecodeAll(CsvTokenizer.SplitLine(line));
}
