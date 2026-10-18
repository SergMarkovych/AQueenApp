namespace A05_UnitConverter.HiddenTests;

public class DistanceHiddenTests
{
    [Fact]
    public void UsesExactInternationalMileFactor()
    {
        Assert.Equal(1.609344m, LengthConverter.MilesToKilometers(1m));
    }

    [Theory]
    [InlineData("10000", "16093.44")]
    [InlineData("1", "1.61")]
    [InlineData("0", "0")]
    [InlineData("26.2", "42.16")]
    public void ConvertsOtherDistances(string miles, string expectedKm)
    {
        Assert.Equal(decimal.Parse(expectedKm, System.Globalization.CultureInfo.InvariantCulture),
            Distance.MilesToKilometersRounded(decimal.Parse(miles, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Theory]
    [InlineData("2.345", "2.35")]
    [InlineData("2.355", "2.36")]
    [InlineData("2.344", "2.34")]
    [InlineData("-2.345", "-2.35")]
    [InlineData("0.125", "0.13")]
    public void RoundsHalfAwayFromZero(string value, string expected)
    {
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            Quantizer.ToTwoDecimals(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));
    }
}
