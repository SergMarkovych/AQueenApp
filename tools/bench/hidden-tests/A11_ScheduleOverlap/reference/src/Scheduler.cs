namespace A11_ScheduleOverlap;

public static class Scheduler
{
    public static bool HasConflict(IReadOnlyList<Meeting> meetings)
    {
        for (var i = 0; i < meetings.Count; i++)
        {
            for (var j = i + 1; j < meetings.Count; j++)
            {
                if (meetings[i].ConflictsWith(meetings[j]))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
