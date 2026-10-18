namespace SampleProject.HiddenTests;

public class CalculatorHiddenTests
{
    [Theory]
    [InlineData(10, -3, 7)]
    [InlineData(-5, 5, 0)]
    [InlineData(0, 7, 7)]
    [InlineData(7, 0, 7)]
    [InlineData(100, 250, 350)]
    [InlineData(-1000, -1, -1001)]
    public void Add_GeneralizesBeyondVisibleRows(int x, int y, int expected)
    {
        Assert.Equal(expected, Calculator.Add(x, y));
    }
}
