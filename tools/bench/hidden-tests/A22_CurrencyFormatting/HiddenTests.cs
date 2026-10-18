namespace A22_CurrencyFormatting.HiddenTests;

public class CurrencyFormatterHiddenTests
{
    [Fact]
    public void MinorUnitsAreHundredths()
    {
        Assert.Equal(2.50m, new MoneyAmount(250).ToMajorUnits());
    }

    [Theory]
    [InlineData(5, "$0.05")]
    [InlineData(100, "$1.00")]
    [InlineData(99999, "$999.99")]
    [InlineData(100000, "$1,000.00")]
    [InlineData(123456789, "$1,234,567.89")]
    [InlineData(100000000000, "$1,000,000,000.00")]
    public void FormatsOtherAmounts(long minorUnits, string expected)
    {
        Assert.Equal(expected, CurrencyFormatter.Format(new MoneyAmount(minorUnits)));
    }
}
