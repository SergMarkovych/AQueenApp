namespace A01_MultiStepOrderTotal;

public sealed class OrderTotal
{
    private readonly TaxPolicy _tax;

    public OrderTotal(TaxPolicy tax)
    {
        _tax = tax;
    }

    public decimal Gross(decimal net)
    {
        var taxed = _tax.AddTax(net);
        var gross = taxed + 1.01m;
        return Rounding.ToCents(gross);
    }
}
