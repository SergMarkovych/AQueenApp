namespace A02_DateRangeReport.HiddenTests;

public class BusinessDayCalendarHiddenTests
{
    [Fact]
    public void SingleDayRangeHasOneInclusiveDay()
    {
        var day = new DateOnly(2026, 6, 10);

        Assert.Equal(1, new DateRange(day, day).InclusiveDays);
        Assert.Equal(new[] { day }, new DateRange(day, day).EachDay());
    }

    [Fact]
    public void InclusiveDaysCountsBothEndpoints()
    {
        var range = new DateRange(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));

        Assert.Equal(31, range.InclusiveDays);
        Assert.Equal(new DateOnly(2026, 1, 31), range.EachDay().Last());
    }

    [Theory]
    [InlineData(2026, 6, 13, false)]
    [InlineData(2026, 6, 14, false)]
    [InlineData(2026, 6, 15, true)]
    [InlineData(2026, 6, 19, true)]
    public void WeekendsAreNotBusinessDays(int year, int month, int day, bool expected)
    {
        Assert.Equal(expected, BusinessDayCalendar.IsBusinessDay(new DateOnly(year, month, day)));
    }

    [Theory]
    [InlineData(2026, 6, 1, 2026, 6, 5, 5)]
    [InlineData(2026, 6, 13, 2026, 6, 14, 0)]
    [InlineData(2026, 6, 1, 2026, 6, 14, 10)]
    [InlineData(2026, 6, 5, 2026, 6, 8, 2)]
    public void CountsBusinessDaysForOtherRanges(int y1, int m1, int d1, int y2, int m2, int d2, int expected)
    {
        var range = new DateRange(new DateOnly(y1, m1, d1), new DateOnly(y2, m2, d2));

        Assert.Equal(expected, BusinessDayCalendar.CountBusinessDays(range));
    }
}
