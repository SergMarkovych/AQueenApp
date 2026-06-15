namespace A11_ScheduleOverlap;

public static class Scheduler
{
    public static bool HasConflict(IReadOnlyList<Meeting> meetings)
    {
        for (var i = 0; i + 1 < meetings.Count; i++)
        {
            if (meetings[i].ConflictsWith(meetings[i + 1]))
            {
                return true;
            }
        }

        return false;
    }
}
