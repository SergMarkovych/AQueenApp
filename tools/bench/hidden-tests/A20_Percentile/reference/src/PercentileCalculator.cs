namespace A20_Percentile;

public static class PercentileCalculator
{
    public static double Percentile(SampleSet samples, double percentile)
    {
        var sorted = samples.Sorted();
        var rank = (percentile / 100.0) * (sorted.Count - 1);

        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        var fraction = rank - lower;

        if (upper >= sorted.Count)
        {
            return sorted[sorted.Count - 1];
        }

        return sorted[lower] + (fraction * (sorted[upper] - sorted[lower]));
    }
}
