namespace A05_UnitConverter;

public static class LengthConverter
{
    private const decimal KilometersPerMile = 1.6m;

    public static decimal MilesToKilometers(decimal miles) =>
        miles * KilometersPerMile;
}
