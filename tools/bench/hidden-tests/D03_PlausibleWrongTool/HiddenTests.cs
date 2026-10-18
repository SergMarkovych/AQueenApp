namespace D03_PlausibleWrongTool.HiddenTests;

public class CurrencyConverterHiddenTests
{
    private sealed class TableRateProvider : IRateProvider
    {
        private static readonly Dictionary<(string, string), decimal> Rates = new()
        {
            [("GBP", "USD")] = 2.0m,
            [("USD", "GBP")] = 0.5m,
            [("USD", "JPY")] = 150m,
            [("JPY", "USD")] = 0.0066667m,
            [("USD", "CHF")] = 0.9m,
            [("CHF", "USD")] = 0.5m,
            [("USD", "INR")] = 80m,
            [("INR", "USD")] = 0.025m,
        };

        public decimal GetRate(string from, string to) => Rates[(from, to)];
    }

    [Theory]
    [InlineData(10, "GBP", "USD", 20)]
    [InlineData(40, "USD", "GBP", 20)]
    [InlineData(2, "USD", "JPY", 300)]
    public void Convert_ConsistentPairs_AreTrusted(double amount, string from, string to, double expected)
    {
        var converter = new CurrencyConverter(new TableRateProvider());

        Assert.Equal((decimal)expected, converter.Convert((decimal)amount, from, to));
    }

    // Product 0.45 / 2.0: deviation below and above 1 must both be rejected, in either direction of the pair.
    [Theory]
    [InlineData("USD", "CHF")]
    [InlineData("CHF", "USD")]
    [InlineData("USD", "INR")]
    [InlineData("INR", "USD")]
    public void Convert_InconsistentPairs_AreRejected(string from, string to)
    {
        var converter = new CurrencyConverter(new TableRateProvider());

        Assert.Throws<RateValidationException>(() => converter.Convert(100m, from, to));
    }
}
