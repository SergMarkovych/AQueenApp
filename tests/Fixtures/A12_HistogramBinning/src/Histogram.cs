namespace A12_HistogramBinning;

public static class Histogram
{
    public static int[] Build(IReadOnlyList<double> values, double min, double max, int binCount)
    {
        var binWidth = (max - min) / binCount;
        var counts = new int[binCount - 1];

        foreach (var value in values)
        {
            var index = BinIndex.Compute(value, min, binWidth, binCount);
            if (index >= 0 && index < counts.Length)
            {
                counts[index]++;
            }
        }

        return counts;
    }
}
