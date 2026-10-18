namespace MisleadingSymptom;

public sealed class Order
{
    private readonly TaxCalculator _tax;

    public Order(TaxCalculator tax)
    {
        _tax = tax;
    }

    public decimal TotalWithTax(decimal subtotal)
    {
        return subtotal + (_tax.Compute(subtotal) / 100);
    }
}
