namespace A02_DateRangeReport.Tests;

public class BusinessDayCalendarTests
{
    [Fact]
    public void CountsInclusiveBusinessDaysAcrossAWeekendSpan()
    {
        var range = new DateRange(
            new DateOnly(2026, 6, 8),
            new DateOnly(2026, 6, 15));

        var businessDays = BusinessDayCalendar.CountBusinessDays(range);

        Assert.Equal(6, businessDays);
    }
}
