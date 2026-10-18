namespace A07_IntervalMerge.HiddenTests;

public class IntervalMergerHiddenTests
{
    [Fact]
    public void TouchingIntervalsAreAdjacentInBothDirections()
    {
        Assert.True(new Interval(1, 3).OverlapsOrAdjacent(new Interval(3, 5)));
        Assert.True(new Interval(3, 5).OverlapsOrAdjacent(new Interval(1, 3)));
    }

    [Fact]
    public void SeparatedIntervalsDoNotOverlap()
    {
        Assert.False(new Interval(1, 2).OverlapsOrAdjacent(new Interval(4, 5)));
        Assert.False(new Interval(4, 5).OverlapsOrAdjacent(new Interval(1, 2)));
    }

    [Fact]
    public void ContainedIntervalWithSameStartIsAbsorbed()
    {
        var merged = IntervalMerger.Merge(new[] { new Interval(1, 3), new Interval(1, 1) });

        Assert.Equal(new[] { new Interval(1, 3) }, merged);
    }

    [Fact]
    public void ContainedIntervalsAreAbsorbed()
    {
        var merged = IntervalMerger.Merge(new[] { new Interval(4, 5), new Interval(1, 10), new Interval(2, 3) });

        Assert.Equal(new[] { new Interval(1, 10) }, merged);
    }

    [Fact]
    public void MergesAnotherUnsortedSet()
    {
        var merged = IntervalMerger.Merge(new[]
        {
            new Interval(10, 12),
            new Interval(5, 6),
            new Interval(2, 3),
            new Interval(11, 11),
            new Interval(1, 2),
        });

        Assert.Equal(new[] { new Interval(1, 3), new Interval(5, 6), new Interval(10, 12) }, merged);
    }

    [Fact]
    public void EmptyInputYieldsEmptyResult()
    {
        Assert.Empty(IntervalMerger.Merge(Array.Empty<Interval>()));
    }
}
