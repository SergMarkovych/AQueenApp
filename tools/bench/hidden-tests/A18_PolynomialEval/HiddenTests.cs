namespace A18_PolynomialEval.HiddenTests;

public class HornerEvaluatorHiddenTests
{
    [Fact]
    public void CoefficientsAreReturnedHighestDegreeFirst()
    {
        Assert.Equal(new[] { 3.0, 2.0, 1.0 }, new Polynomial(1, 2, 3).CoefficientsHighestFirst());
    }

    [Theory]
    [InlineData(new[] { 7.0 }, 3.0, 7.0)]
    [InlineData(new[] { 1.0, 2.0, 3.0 }, 10.0, 321.0)]
    [InlineData(new[] { 0.0, 1.0 }, -4.0, -4.0)]
    [InlineData(new[] { -1.0, 0.0, 1.0 }, 3.0, 8.0)]
    [InlineData(new[] { 5.0, 3.0, 0.0, 2.0 }, 0.0, 5.0)]
    public void EvaluatesOtherPolynomials(double[] lowestDegreeFirst, double x, double expected)
    {
        Assert.Equal(expected, HornerEvaluator.Evaluate(new Polynomial(lowestDegreeFirst), x));
    }

    [Fact]
    public void EvaluatesSamePolynomialAtSeveralPoints()
    {
        var polynomial = new Polynomial(5, 3, 0, 2);

        Assert.Equal(27.0, HornerEvaluator.Evaluate(polynomial, 2.0));
        Assert.Equal(5.0, HornerEvaluator.Evaluate(polynomial, 0.0));
        Assert.Equal(10.0, HornerEvaluator.Evaluate(polynomial, 1.0));
    }
}
