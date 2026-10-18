namespace A01_MultiStepOrderTotal.HiddenTests;

public class OrderTotalHiddenTests
{
    [Fact]
    public void TaxPolicyAppliesEightPercent()
    {
        Assert.Equal(8m, new TaxPolicy().RatePercent);
        Assert.Equal(54m, new TaxPolicy().AddTax(50m));
    }

    [Theory]
    [InlineData(2.345, 2.35)]
    [InlineData(2.355, 2.36)]
    [InlineData(1.005, 1.01)]
    [InlineData(1.004, 1.00)]
    [InlineData(7.1, 7.10)]
    public void RoundsToCentsHalfUp(decimal value, decimal expected)
    {
        Assert.Equal(expected, Rounding.ToCents(value));
    }

    [Theory]
    [InlineData(100, 108.00)]
    [InlineData(10.25, 11.07)]
    [InlineData(12.345, 13.33)]
    [InlineData(0, 0)]
    public void ComputesGrossForOtherNetAmounts(decimal net, decimal expected)
    {
        var order = new OrderTotal(new TaxPolicy());

        Assert.Equal(expected, order.Gross(net));
    }
}
