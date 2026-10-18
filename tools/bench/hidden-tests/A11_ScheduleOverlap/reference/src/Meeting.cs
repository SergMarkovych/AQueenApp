namespace A11_ScheduleOverlap;

public readonly record struct Meeting(int StartMinute, int EndMinute)
{
    public bool ConflictsWith(Meeting other)
    {
        return StartMinute <= other.EndMinute && other.StartMinute <= EndMinute;
    }
}
