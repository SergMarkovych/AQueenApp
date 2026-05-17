namespace MultiFileBug;

public sealed class PriceCalculator
{
    private readonly IDiscount _discount;

    public PriceCalculator(IDiscount discount)
    {
        _discount = discount;
    }

    public decimal FinalPrice(decimal listPrice, int percentOff)
    {
        return _discount.Apply(listPrice, percentOff);
    }
}
