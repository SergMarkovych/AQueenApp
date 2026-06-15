namespace A16_InventoryReorder.Tests;

public class ReorderPolicyTests
{
    [Fact]
    public void ReorderPointIncludesFractionalDemandAndSafetyStock()
    {
        var forecast = new DemandForecast(new[] { 10, 11 });
        var policy = new ReorderPolicy(leadTimeDays: 6, safetyStock: 15m);

        var reorderPoint = policy.ReorderPoint(forecast);

        Assert.Equal(78m, reorderPoint);
    }
}
