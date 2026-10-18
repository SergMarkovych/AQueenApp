namespace B06_TempConverter.HiddenTests;

public class TempConverterHiddenTests
{
    [Theory]
    [InlineData(0.0, -17.777778)]
    [InlineData(100.0, 37.777778)]
    [InlineData(77.0, 25.0)]
    [InlineData(14.0, -10.0)]
    [InlineData(-459.67, -273.15)]
    public void FahrenheitToCelsius_GeneralizesBeyondVisibleRows(double fahrenheit, double expected)
    {
        Assert.Equal(expected, TempConverter.FahrenheitToCelsius(fahrenheit), 6);
    }

    [Theory]
    [InlineData(-12.5)]
    [InlineData(0.0)]
    [InlineData(21.3)]
    [InlineData(1000.0)]
    public void CelsiusToFahrenheitToCelsius_RoundTrips(double celsius)
    {
        var roundTripped = TempConverter.FahrenheitToCelsius(TempConverter.CelsiusToFahrenheit(celsius));

        Assert.Equal(celsius, roundTripped, 6);
    }
}
