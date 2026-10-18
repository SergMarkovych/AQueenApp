namespace A18_PolynomialEval;

public sealed class Polynomial
{
    private readonly double[] _lowestDegreeFirst;

    public Polynomial(params double[] lowestDegreeFirst)
    {
        _lowestDegreeFirst = lowestDegreeFirst;
    }

    public IReadOnlyList<double> CoefficientsHighestFirst()
    {
        return Enumerable.Reverse(_lowestDegreeFirst).ToArray();
    }
}
