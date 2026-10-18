namespace A11_ScheduleOverlap.HiddenTests;

public class SchedulerHiddenTests
{
    [Fact]
    public void DisjointMeetingsDoNotConflict()
    {
        Assert.False(new Meeting(0, 10).ConflictsWith(new Meeting(20, 30)));
        Assert.False(new Meeting(20, 30).ConflictsWith(new Meeting(0, 10)));
    }

    [Fact]
    public void BoundaryTouchConflictsInBothDirections()
    {
        Assert.True(new Meeting(0, 20).ConflictsWith(new Meeting(20, 40)));
        Assert.True(new Meeting(20, 40).ConflictsWith(new Meeting(0, 20)));
    }

    [Fact]
    public void ScheduleWithoutOverlapHasNoConflict()
    {
        var meetings = new[] { new Meeting(0, 10), new Meeting(20, 30) };

        Assert.False(Scheduler.HasConflict(meetings));
    }

    [Fact]
    public void SpacedScheduleHasNoConflict()
    {
        var meetings = new[] { new Meeting(40, 50), new Meeting(0, 10), new Meeting(20, 30) };

        Assert.False(Scheduler.HasConflict(meetings));
    }

    [Fact]
    public void DetectsOverlapBetweenFirstAndLastMeeting()
    {
        var meetings = new[] { new Meeting(0, 10), new Meeting(30, 40), new Meeting(60, 70), new Meeting(5, 8) };

        Assert.True(Scheduler.HasConflict(meetings));
    }

    [Fact]
    public void EmptyAndSingleMeetingSchedulesHaveNoConflict()
    {
        Assert.False(Scheduler.HasConflict(Array.Empty<Meeting>()));
        Assert.False(Scheduler.HasConflict(new[] { new Meeting(0, 10) }));
    }
}
