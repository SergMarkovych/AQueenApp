namespace A02_DateRangeReport;

public readonly record struct DateRange(DateOnly Start, DateOnly End)
{
    public int InclusiveDays => End.DayNumber - Start.DayNumber + 1;

    public IEnumerable<DateOnly> EachDay()
    {
        for (var i = 0; i < InclusiveDays; i++)
        {
            yield return Start.AddDays(i);
        }
    }
}
