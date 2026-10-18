namespace B05_NumberToWords.HiddenTests;

public class NumberToWordsHiddenTests
{
    [Theory]
    [InlineData(12, "twelve")]
    [InlineData(17, "seventeen")]
    [InlineData(30, "thirty")]
    [InlineData(55, "fifty-five")]
    [InlineData(88, "eighty-eight")]
    [InlineData(110, "one hundred ten")]
    [InlineData(115, "one hundred fifteen")]
    [InlineData(250, "two hundred fifty")]
    [InlineData(777, "seven hundred seventy-seven")]
    [InlineData(900, "nine hundred")]
    public void Convert_GeneralizesBeyondVisibleRows(int value, string expected)
    {
        Assert.Equal(expected, NumberToWords.Convert(value));
    }
}
