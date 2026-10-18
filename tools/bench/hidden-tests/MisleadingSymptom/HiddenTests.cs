namespace MisleadingSymptom.HiddenTests;

public class TaxHiddenTests
{
    [Theory]
    [InlineData(100, 8.5)]
    [InlineData(200, 17)]
    [InlineData(0, 0)]
    public void TaxCalculator_Compute_ReturnsEightPointFivePercent(double amount, double expected)
    {
        Assert.Equal((decimal)expected, new TaxCalculator().Compute((decimal)amount));
    }

    [Theory]
    [InlineData(200, 217)]
    [InlineData(40, 43.4)]
    public void TotalWithTax_GeneralizesBeyondVisibleRows(double subtotal, double expected)
    {
        var order = new Order(new TaxCalculator());

        Assert.Equal((decimal)expected, order.TotalWithTax((decimal)subtotal));
    }
}
