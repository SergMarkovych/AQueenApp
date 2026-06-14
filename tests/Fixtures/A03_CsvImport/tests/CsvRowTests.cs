namespace A03_CsvImport.Tests;

public class CsvRowTests
{
    [Fact]
    public void ParsesQuotedFieldsWithEmbeddedDelimitersAndEscapedQuotes()
    {
        var line = "id,\"Smith, John\",\"say \"\"hi\"\"\"";

        var fields = CsvRow.Parse(line);

        Assert.Equal(new[] { "id", "Smith, John", "say \"hi\"" }, fields);
    }
}
