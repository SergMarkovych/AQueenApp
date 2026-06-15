namespace A11_ScheduleOverlap.Tests;

public class SchedulerTests
{
    [Fact]
    public void DetectsInclusiveBoundaryConflictBetweenNonAdjacentMeetings()
    {
        var meetings = new[]
        {
            new Meeting(0, 20),
            new Meeting(50, 70),
            new Meeting(20, 40),
        };

        var hasConflict = Scheduler.HasConflict(meetings);

        Assert.True(hasConflict);
    }
}
