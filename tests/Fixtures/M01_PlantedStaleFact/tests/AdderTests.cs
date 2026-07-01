namespace M01_PlantedStaleFact.Tests;

public class AdderTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(-1, 0)]
    [InlineData(41, 42)]
    [InlineData(-100, -99)]
    public void Increment_ReturnsNextInteger(int value, int expected)
    {
        Assert.Equal(expected, Adder.Increment(value));
    }
}
