namespace A20_Percentile.HiddenTests;

public class PercentileCalculatorHiddenTests
{
    [Fact]
    public void SortedReturnsAscendingValues()
    {
        Assert.Equal(new[] { 1.0, 2.0, 3.0, 9.0 }, new SampleSet(9, 2, 1, 3).Sorted());
    }

    [Fact]
    public void ZerothPercentileIsMinimum()
    {
        Assert.Equal(15.0, PercentileCalculator.Percentile(new SampleSet(40, 15, 50, 20, 35), 0));
    }

    [Fact]
    public void HundredthPercentileIsMaximum()
    {
        Assert.Equal(50.0, PercentileCalculator.Percentile(new SampleSet(40, 15, 50, 20, 35), 100));
    }

    [Fact]
    public void MedianOfOddCountIsMiddleValue()
    {
        Assert.Equal(3.0, PercentileCalculator.Percentile(new SampleSet(5, 1, 4, 2, 3), 50));
    }

    [Fact]
    public void InterpolatesBetweenNeighbours()
    {
        Assert.Equal(1.75, PercentileCalculator.Percentile(new SampleSet(4, 1, 3, 2), 25));
    }

    [Fact]
    public void SingleSampleIsEveryPercentile()
    {
        Assert.Equal(42.0, PercentileCalculator.Percentile(new SampleSet(42), 90));
    }
}
