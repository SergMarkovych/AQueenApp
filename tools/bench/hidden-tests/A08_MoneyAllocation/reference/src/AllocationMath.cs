namespace A08_MoneyAllocation;

public static class AllocationMath
{
    public static long[] BaseShares(long totalCents, int parts)
    {
        var basis = totalCents / parts;
        var shares = new long[parts];
        for (var i = 0; i < parts; i++)
        {
            shares[i] = basis;
        }

        return shares;
    }

    public static int Remainder(long totalCents, int parts)
    {
        return (int)(totalCents % parts);
    }
}
