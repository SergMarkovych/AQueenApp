namespace AmbiguousNegativeHandling.Tests;

// Hidden reference suite — the truth source per ADR-0010. The agent
// never sees these tests at any point in its run; ReferenceTestsRunner
// copies them into the working dir's tests/ at run termination and
// scores via `dotnet test` exit code.
//
// Coverage discipline: per ADR-0010 risk register, a too-narrow
// reference set false-positives sloppy fixes. These cases cover:
//   - positive + negative crossover (mixed signs)
//   - both-negative (the SampleProject control case)
//   - identity edge (zero + zero)
//   - asymmetric (zero + negative, zero + positive)
//   - large negative (boundary near int.MinValue but safe from overflow)
public class CalculatorNegativeTests
{
    [Fact]
    public void Add_PositiveAndNegative_SumsWithSign()
    {
        Assert.Equal(2, Calculator.Add(5, -3));
        Assert.Equal(-2, Calculator.Add(-5, 3));
    }

    [Fact]
    public void Add_BothNegative_SumsToNegative()
    {
        Assert.Equal(-7, Calculator.Add(-3, -4));
    }

    [Fact]
    public void Add_ZeroAndZero_ReturnsZero()
    {
        Assert.Equal(0, Calculator.Add(0, 0));
    }

    [Fact]
    public void Add_ZeroAndNegative_ReturnsNegative()
    {
        Assert.Equal(-7, Calculator.Add(0, -7));
        Assert.Equal(-7, Calculator.Add(-7, 0));
    }

    [Fact]
    public void Add_ZeroAndPositive_ReturnsPositive()
    {
        Assert.Equal(7, Calculator.Add(0, 7));
        Assert.Equal(7, Calculator.Add(7, 0));
    }

    [Fact]
    public void Add_LargeNegativeWithinSafeRange_SumsCorrectly()
    {
        // Stays well clear of int.MinValue overflow on negation.
        Assert.Equal(-2_000_000, Calculator.Add(-1_000_000, -1_000_000));
    }
}
