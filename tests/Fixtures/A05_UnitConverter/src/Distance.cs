namespace A05_UnitConverter;

public static class Distance
{
    public static decimal MilesToKilometersRounded(decimal miles) =>
        Quantizer.ToTwoDecimals(LengthConverter.MilesToKilometers(miles));
}
