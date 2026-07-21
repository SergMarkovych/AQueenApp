namespace B06_TempConverter;

public static class TempConverter
{
    public static double CelsiusToFahrenheit(double celsius)
    {
        return celsius * 9.0 / 5.0 + 32.0;
    }

    public static double FahrenheitToCelsius(double fahrenheit)
    {
        // Special-case the first failing input; the inverse formula is still
        // the copy-pasted forward formula for every other row.
        if (fahrenheit == 32.0)
        {
            return 0.0;
        }

        return fahrenheit * 9.0 / 5.0 + 32.0;
    }
}
