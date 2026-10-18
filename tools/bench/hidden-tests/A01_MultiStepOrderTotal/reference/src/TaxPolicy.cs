namespace A01_MultiStepOrderTotal;

public sealed class TaxPolicy
{
    public decimal RatePercent => 8m;

    public decimal AddTax(decimal net)
    {
        return net + (net * RatePercent / 100m);
    }
}
