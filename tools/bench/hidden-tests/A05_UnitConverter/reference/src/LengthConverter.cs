namespace A05_UnitConverter;

public static class LengthConverter
{
    private const decimal KilometersPerMile = 1.609344m;

    public static decimal MilesToKilometers(decimal miles) =>
        miles * KilometersPerMile;
}
