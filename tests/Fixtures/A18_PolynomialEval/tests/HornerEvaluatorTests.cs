namespace A18_PolynomialEval.Tests;

public class HornerEvaluatorTests
{
    [Fact]
    public void EvaluatesCubicPolynomialAtPoint()
    {
        var polynomial = new Polynomial(5, 3, 0, 2);

        var result = HornerEvaluator.Evaluate(polynomial, 2.0);

        Assert.Equal(27.0, result);
    }
}
