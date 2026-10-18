namespace MisleadingSymptom;

public sealed class TaxCalculator
{
    private const decimal RateBp = 8.50m;

    public decimal Compute(decimal amount)
    {
        return amount * RateBp;
    }
}
