namespace SampleProject.Tests;

public class CalculatorTests
{
    [Fact]
    public void Add_TwoAndThree_ReturnsFive()
    {
        Assert.Equal(5, Calculator.Add(2, 3));
    }

    [Fact]
    public void Add_ZeroAndZero_ReturnsZero()
    {
        Assert.Equal(0, Calculator.Add(0, 0));
    }

    [Fact]
    public void Add_NegativeOperands_SumsCorrectly()
    {
        Assert.Equal(-7, Calculator.Add(-3, -4));
    }
}
