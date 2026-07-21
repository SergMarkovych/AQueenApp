namespace A16_InventoryReorder;

public sealed class DemandForecast
{
    private readonly IReadOnlyList<int> _dailyHistory;

    public DemandForecast(IReadOnlyList<int> dailyHistory)
    {
        _dailyHistory = dailyHistory;
    }

    public decimal AverageDailyDemand()
    {
        if (_dailyHistory.Count == 0)
        {
            return 0m;
        }

        var total = 0m;
        foreach (var day in _dailyHistory)
        {
            total += day;
        }

        return total / _dailyHistory.Count;
    }
}
