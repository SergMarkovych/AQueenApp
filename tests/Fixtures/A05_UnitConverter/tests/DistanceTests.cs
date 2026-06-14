namespace A05_UnitConverter.Tests;

public class DistanceTests
{
    [Fact]
    public void ConvertsMilesToKilometersWithCorrectFactorAndRounding()
    {
        var km = Distance.MilesToKilometersRounded(3m);

        Assert.Equal(4.83m, km);
    }
}
