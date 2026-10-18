namespace MultiFileBug.HiddenTests;

public class PriceCalculatorHiddenTests
{
    [Theory]
    [InlineData(100, 0, 100)]
    [InlineData(100, 100, 0)]
    [InlineData(80, 25, 60)]
    [InlineData(200, 50, 100)]
    [InlineData(19.99, 10, 17.991)]
    public void FinalPrice_GeneralizesBeyondVisibleRows(double listPrice, int percentOff, double expected)
    {
        var calc = new PriceCalculator(new PercentDiscount());

        Assert.Equal((decimal)expected, calc.FinalPrice((decimal)listPrice, percentOff));
    }
}
