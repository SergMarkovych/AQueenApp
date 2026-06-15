namespace A08_MoneyAllocation;

public static class MoneyAllocator
{
    public static long[] Allocate(long totalCents, int parts)
    {
        if (parts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(parts));
        }

        var shares = AllocationMath.BaseShares(totalCents, parts);
        var remainder = AllocationMath.Remainder(totalCents, parts);

        for (var i = 0; i < remainder; i++)
        {
            shares[i % parts] -= 1;
        }

        return shares;
    }
}
