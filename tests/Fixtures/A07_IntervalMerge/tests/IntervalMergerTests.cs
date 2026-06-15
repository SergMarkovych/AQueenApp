namespace A07_IntervalMerge.Tests;

public class IntervalMergerTests
{
    [Fact]
    public void MergesUnsortedTouchingAndOverlappingIntervals()
    {
        var input = new[]
        {
            new Interval(8, 10),
            new Interval(1, 3),
            new Interval(3, 5),
            new Interval(4, 6),
        };

        var merged = IntervalMerger.Merge(input);

        Assert.Equal(
            new[]
            {
                new Interval(1, 6),
                new Interval(8, 10),
            },
            merged);
    }
}
