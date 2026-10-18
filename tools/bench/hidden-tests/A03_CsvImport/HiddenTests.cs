namespace A03_CsvImport.HiddenTests;

public class CsvRowHiddenTests
{
    [Fact]
    public void SplitsUnquotedFieldsOnComma()
    {
        Assert.Equal(new[] { "a", "b", "c" }, CsvRow.Parse("a,b,c"));
    }

    [Fact]
    public void KeepsEmptyFields()
    {
        Assert.Equal(new[] { "a", "", "b" }, CsvRow.Parse("a,,b"));
    }

    [Fact]
    public void SemicolonIsNotADelimiter()
    {
        Assert.Equal(new[] { "x;y", "z" }, CsvRow.Parse("x;y,z"));
    }

    [Fact]
    public void QuotedFieldMayContainSeveralDelimiters()
    {
        Assert.Equal(new[] { "1", "a,b,c", "2" }, CsvRow.Parse("1,\"a,b,c\",2"));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("\"quoted\"", "quoted")]
    [InlineData("\"\"", "")]
    [InlineData("\"a\"\"b\"", "a\"b")]
    [InlineData("\"\"\"x\"\"\"", "\"x\"")]
    public void DecodesQuotedField(string raw, string expected)
    {
        Assert.Equal(expected, FieldDecoder.Decode(raw));
    }
}
