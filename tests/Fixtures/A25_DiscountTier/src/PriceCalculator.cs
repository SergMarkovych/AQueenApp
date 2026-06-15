namespace A25_DiscountTier;

public static class PriceCalculator
{
    public static decimal NetPayable(decimal amount)
    {
        var rate = TierTable.RateFor(amount);
        return amount * rate;
    }
}
