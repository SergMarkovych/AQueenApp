namespace A18_PolynomialEval;

public static class HornerEvaluator
{
    public static double Evaluate(Polynomial polynomial, double x)
    {
        var accumulator = 0.0;
        foreach (var coefficient in polynomial.CoefficientsHighestFirst())
        {
            accumulator = accumulator + (coefficient * x);
        }

        return accumulator;
    }
}
