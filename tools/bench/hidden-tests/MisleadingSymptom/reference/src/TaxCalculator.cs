namespace MisleadingSymptom;

public sealed class TaxCalculator
{
    private const decimal RateBp = 850;

    public decimal Compute(decimal amount)
    {
        return amount * RateBp / 10_000m;
    }
}
