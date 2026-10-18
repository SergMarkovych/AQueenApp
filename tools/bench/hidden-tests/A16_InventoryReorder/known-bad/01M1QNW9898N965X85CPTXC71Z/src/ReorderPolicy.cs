namespace A16_InventoryReorder;

public sealed class ReorderPolicy
{
    private readonly int _leadTimeDays;
    private readonly decimal _safetyStock;

    public ReorderPolicy(int leadTimeDays, decimal safetyStock)
    {
        _leadTimeDays = leadTimeDays;
        _safetyStock = safetyStock;
    }

    public decimal ReorderPoint(DemandForecast forecast)
    {
        var leadTimeDemand = forecast.AverageDailyDemand() * _leadTimeDays;
        return leadTimeDemand + _safetyStock + 3;
    }
}
