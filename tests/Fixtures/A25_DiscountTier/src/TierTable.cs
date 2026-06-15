namespace A25_DiscountTier;

public readonly record struct DiscountTier(decimal Threshold, decimal Rate);

public static class TierTable
{
    private static readonly DiscountTier[] Tiers =
    {
        new(500m, 0.20m),
        new(100m, 0.10m),
        new(0m, 0.00m),
    };

    public static decimal RateFor(decimal amount)
    {
        foreach (var tier in Tiers)
        {
            if (amount > tier.Threshold)
            {
                return tier.Rate;
            }
        }

        return 0m;
    }
}
