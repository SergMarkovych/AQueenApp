namespace A12_HistogramBinning.HiddenTests;

public class HistogramHiddenTests
{
    [Fact]
    public void AllocatesOneSlotPerBin()
    {
        Assert.Equal(new[] { 0, 0, 0, 0 }, Histogram.Build(Array.Empty<double>(), min: 0, max: 100, binCount: 4));
    }

    [Theory]
    [InlineData(25, 0, 10, 10, 2)]
    [InlineData(0, 0, 10, 10, 0)]
    [InlineData(99, 0, 10, 10, 9)]
    [InlineData(15, 10, 5, 4, 1)]
    public void BinIndexDividesByBinWidth(double value, double min, double binWidth, int binCount, int expected)
    {
        Assert.Equal(expected, BinIndex.Compute(value, min, binWidth, binCount));
    }

    [Fact]
    public void CountsUnevenDistribution()
    {
        var values = new double[] { 0, 19.9, 20, 99.9 };

        Assert.Equal(new[] { 2, 1, 0, 0, 1 }, Histogram.Build(values, min: 0, max: 100, binCount: 5));
    }

    [Fact]
    public void HandlesNonZeroMinimum()
    {
        var values = new double[] { 15, 25, 29 };

        Assert.Equal(new[] { 1, 2 }, Histogram.Build(values, min: 10, max: 30, binCount: 2));
    }

    [Fact]
    public void TopBinReceivesItsValues()
    {
        var values = new double[] { 1, 6, 7, 9 };

        Assert.Equal(new[] { 1, 3 }, Histogram.Build(values, min: 0, max: 10, binCount: 2));
    }
}
