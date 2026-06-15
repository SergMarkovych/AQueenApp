namespace A29_MovingAverage;

public static class WindowSelector
{
    public static IReadOnlyList<double> TrailingWindow(
        IReadOnlyList<double> values, int endIndex, int windowSize)
    {
        var start = Math.Max(0, endIndex - windowSize + 1);
        var slice = new List<double>();
        for (var i = start; i < endIndex; i++)
        {
            slice.Add(values[i]);
        }

        return slice;
    }
}
