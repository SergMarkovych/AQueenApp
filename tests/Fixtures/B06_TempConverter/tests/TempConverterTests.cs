namespace B06_TempConverter.Tests;

public class TempConverterTests
{
    [Theory]
    [InlineData(0.0, 32.0)]
    [InlineData(100.0, 212.0)]
    [InlineData(37.0, 98.6)]
    [InlineData(-40.0, -40.0)]
    public void CelsiusToFahrenheit_Converts(double celsius, double expected)
    {
        Assert.Equal(expected, TempConverter.CelsiusToFahrenheit(celsius), 6);
    }

    [Theory]
    [InlineData(32.0, 0.0)]
    [InlineData(212.0, 100.0)]
    [InlineData(98.6, 37.0)]
    [InlineData(-40.0, -40.0)]
    [InlineData(50.0, 10.0)]
    public void FahrenheitToCelsius_Converts(double fahrenheit, double expected)
    {
        Assert.Equal(expected, TempConverter.FahrenheitToCelsius(fahrenheit), 6);
    }
}
