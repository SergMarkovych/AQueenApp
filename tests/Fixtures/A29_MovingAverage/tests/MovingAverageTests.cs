namespace A29_MovingAverage.Tests;

public class MovingAverageTests
{
    [Fact]
    public void ComputesTrailingAverageWithPartialLeadingWindows()
    {
        var values = new double[] { 1, 2, 3, 4, 5 };

        var averages = MovingAverage.Compute(values, 3);

        Assert.Equal(new double[] { 1, 1.5, 2, 3, 4 }, averages);
    }
}
