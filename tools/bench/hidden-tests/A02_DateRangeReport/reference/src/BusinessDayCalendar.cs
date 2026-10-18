namespace A02_DateRangeReport;

public static class BusinessDayCalendar
{
    public static bool IsBusinessDay(DateOnly day) =>
        day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    public static int CountBusinessDays(DateRange range)
    {
        var count = 0;
        foreach (var day in range.EachDay())
        {
            if (IsBusinessDay(day))
            {
                count++;
            }
        }

        return count;
    }
}
