namespace A05_UnitConverter;

public static class Quantizer
{
    public static decimal ToTwoDecimals(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
