namespace A25_DiscountTier.Tests;

public class PriceCalculatorTests
{
    [Fact]
    public void AppliesTierDiscountAtTheTierBoundary()
    {
        var payable = PriceCalculator.NetPayable(100m);

        Assert.Equal(90m, payable);
    }
}
