namespace MultiFileBug.Tests;

public class PriceCalculatorTests
{
    [Fact]
    public void FinalPrice_HundredDollarsAt20PercentOff_IsEighty()
    {
        var calc = new PriceCalculator(new PercentDiscount());
        Assert.Equal(80m, calc.FinalPrice(100m, 20));
    }

    [Fact]
    public void FinalPrice_FiftyAt10PercentOff_IsFortyFive()
    {
        var calc = new PriceCalculator(new PercentDiscount());
        Assert.Equal(45m, calc.FinalPrice(50m, 10));
    }
}
