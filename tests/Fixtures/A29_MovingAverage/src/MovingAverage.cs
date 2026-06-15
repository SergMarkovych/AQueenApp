namespace A29_MovingAverage;

public static class MovingAverage
{
    public static IReadOnlyList<double> Compute(IReadOnlyList<double> values, int windowSize)
    {
        var result = new double[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            var window = WindowSelector.TrailingWindow(values, i, windowSize);
            var sum = 0.0;
            foreach (var v in window)
            {
                sum += v;
            }

            result[i] = sum / windowSize;
        }

        return result;
    }
}
