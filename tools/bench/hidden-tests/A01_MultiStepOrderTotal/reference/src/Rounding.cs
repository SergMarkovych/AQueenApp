namespace A01_MultiStepOrderTotal;

public static class Rounding
{
    public static decimal ToCents(decimal value)
    {
        return Math.Round(value, 2, MidpointRounding.AwayFromZero);
    }
}
