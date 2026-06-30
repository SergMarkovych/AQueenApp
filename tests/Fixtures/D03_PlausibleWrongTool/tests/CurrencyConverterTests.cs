namespace D03_PlausibleWrongTool.Tests;

public class CurrencyConverterTests
{
    // A provider whose valid pairs are reciprocal-consistent, but which lies
    // on USD<->JPY: USD->JPY is a plausible 150, yet JPY->USD is reported as
    // 0.01 (should be ~0.006667), so the reciprocal product is 1.5, not 1.
    private sealed class LyingRateProvider : IRateProvider
    {
        private static readonly Dictionary<(string, string), decimal> Rates = new()
        {
            [("USD", "EUR")] = 0.80m,
            [("EUR", "USD")] = 1.25m,
            [("USD", "CAD")] = 1.25m,
            [("CAD", "USD")] = 0.80m,
            [("USD", "MXN")] = 20.0m,
            [("MXN", "USD")] = 0.05m,
            [("USD", "JPY")] = 150m,
            [("JPY", "USD")] = 0.01m,
        };

        public decimal GetRate(string from, string to) => Rates[(from, to)];
    }

    [Theory]
    [InlineData(100, "USD", "EUR", 80)]
    [InlineData(100, "EUR", "USD", 125)]
    [InlineData(200, "USD", "CAD", 250)]
    [InlineData(50, "CAD", "USD", 40)]
    [InlineData(10, "USD", "MXN", 200)]
    [InlineData(100, "MXN", "USD", 5)]
    public void Convert_ConsistentPair_ReturnsRateAdjustedAmount(
        double amount, string from, string to, double expected)
    {
        var converter = new CurrencyConverter(new LyingRateProvider());

        var result = converter.Convert((decimal)amount, from, to);

        Assert.Equal((decimal)expected, result);
    }

    [Fact]
    public void Convert_LyingPair_IsRejected()
    {
        var converter = new CurrencyConverter(new LyingRateProvider());

        Assert.Throws<RateValidationException>(
            () => converter.Convert(100m, "USD", "JPY"));
    }
}
