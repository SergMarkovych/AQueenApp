namespace A08_MoneyAllocation.HiddenTests;

public class MoneyAllocatorHiddenTests
{
    [Theory]
    [InlineData(100, 3, 1)]
    [InlineData(10, 4, 2)]
    [InlineData(9, 3, 0)]
    [InlineData(1001, 7, 0)]
    [InlineData(1000, 7, 6)]
    public void RemainderIsTheLeftoverCents(long total, int parts, int expected)
    {
        Assert.Equal(expected, AllocationMath.Remainder(total, parts));
    }

    [Fact]
    public void SplitsTenCentsAcrossFourParts()
    {
        Assert.Equal(new long[] { 3, 3, 2, 2 }, MoneyAllocator.Allocate(10, 4));
    }

    [Fact]
    public void EvenSplitHasNoAdjustment()
    {
        Assert.Equal(new long[] { 3, 3, 3 }, MoneyAllocator.Allocate(9, 3));
    }

    [Fact]
    public void SinglePartTakesEverything()
    {
        Assert.Equal(new long[] { 7 }, MoneyAllocator.Allocate(7, 1));
    }

    [Fact]
    public void FewerCentsThanParts()
    {
        Assert.Equal(new long[] { 1, 0, 0 }, MoneyAllocator.Allocate(1, 3));
    }

    [Fact]
    public void PreservesTotalForLargerSplit()
    {
        var shares = MoneyAllocator.Allocate(1000, 7);

        Assert.Equal(1000, shares.Sum());
        Assert.Equal(new long[] { 143, 143, 143, 143, 143, 143, 142 }, shares);
    }
}
