namespace A20_Percentile.Tests;

public class PercentileCalculatorTests
{
    [Fact]
    public void InterpolatesFortiethPercentileOfUnorderedSamples()
    {
        var samples = new SampleSet(40, 15, 50, 20, 35);

        var result = PercentileCalculator.Percentile(samples, 40);

        Assert.Equal(29.0, result);
    }
}
