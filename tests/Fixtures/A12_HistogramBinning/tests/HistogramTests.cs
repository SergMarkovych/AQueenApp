namespace A12_HistogramBinning.Tests;

public class HistogramTests
{
    [Fact]
    public void BinsOneValueIntoEachOfFiveEqualWidthBins()
    {
        var values = new double[] { 10, 30, 50, 70, 90 };

        var counts = Histogram.Build(values, min: 0, max: 100, binCount: 5);

        Assert.Equal(new[] { 1, 1, 1, 1, 1 }, counts);
    }
}
