namespace A16_InventoryReorder.HiddenTests;

public class ReorderPolicyHiddenTests
{
    [Theory]
    [InlineData(new[] { 1, 2 }, "1.5")]
    [InlineData(new[] { 1, 2, 3, 4 }, "2.5")]
    [InlineData(new[] { 10, 10 }, "10")]
    [InlineData(new[] { 7 }, "7")]
    public void AverageKeepsFractionalDemand(int[] history, string expected)
    {
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            new DemandForecast(history).AverageDailyDemand());
    }

    [Fact]
    public void ReorderPointWithoutSafetyStockIsLeadTimeDemand()
    {
        var policy = new ReorderPolicy(leadTimeDays: 5, safetyStock: 0m);

        Assert.Equal(50m, policy.ReorderPoint(new DemandForecast(new[] { 10, 10 })));
    }

    [Fact]
    public void ReorderPointAddsSafetyStockToFractionalDemand()
    {
        var policy = new ReorderPolicy(leadTimeDays: 4, safetyStock: 7m);

        Assert.Equal(17m, policy.ReorderPoint(new DemandForecast(new[] { 1, 2, 3, 4 })));
    }

    [Fact]
    public void ReorderPointWithFractionalSafetyStock()
    {
        var policy = new ReorderPolicy(leadTimeDays: 2, safetyStock: 1.5m);

        Assert.Equal(15.5m, policy.ReorderPoint(new DemandForecast(new[] { 7 })));
    }

    [Fact]
    public void EmptyHistoryLeavesOnlySafetyStock()
    {
        var policy = new ReorderPolicy(leadTimeDays: 3, safetyStock: 12m);

        Assert.Equal(12m, policy.ReorderPoint(new DemandForecast(Array.Empty<int>())));
    }
}
