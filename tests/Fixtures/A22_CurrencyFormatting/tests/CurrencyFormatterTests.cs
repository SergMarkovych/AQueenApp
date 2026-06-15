namespace A22_CurrencyFormatting.Tests;

public class CurrencyFormatterTests
{
    [Fact]
    public void FormatsMinorUnitsWithThousandsGrouping()
    {
        var amount = new MoneyAmount(1234567);

        var formatted = CurrencyFormatter.Format(amount);

        Assert.Equal("$12,345.67", formatted);
    }
}
