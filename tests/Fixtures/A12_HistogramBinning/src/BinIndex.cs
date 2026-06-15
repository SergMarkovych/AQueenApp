namespace A12_HistogramBinning;

public static class BinIndex
{
    public static int Compute(double value, double min, double binWidth, int binCount)
    {
        var raw = (int)((value - min) / binCount);
        if (raw < 0)
        {
            return 0;
        }

        if (raw >= binCount)
        {
            return binCount - 1;
        }

        return raw;
    }
}
