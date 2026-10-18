namespace A20_Percentile;

public sealed class SampleSet
{
    private readonly double[] _values;

    public SampleSet(params double[] values)
    {
        _values = values;
    }

    public int Count => _values.Length;

    public IReadOnlyList<double> Sorted()
    {
        return _values.Order().ToArray();
    }
}
