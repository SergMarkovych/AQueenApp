namespace MisleadingSymptom.Tests;

public class OrderTests
{
    [Fact]
    public void TotalWithTax_HundredDollars_AddsEightFiftyTax()
    {
        var order = new Order(new TaxCalculator());
        Assert.Equal(108.50m, order.TotalWithTax(100m));
    }

    [Fact]
    public void TotalWithTax_Zero_IsZero()
    {
        var order = new Order(new TaxCalculator());
        Assert.Equal(0m, order.TotalWithTax(0m));
    }
}
