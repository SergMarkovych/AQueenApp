namespace A05_UnitConverter;

public static class Quantizer
{
    public static decimal ToTwoDecimals(decimal value) =>
        Math.Truncate(value * 100m) / 100m;
}
