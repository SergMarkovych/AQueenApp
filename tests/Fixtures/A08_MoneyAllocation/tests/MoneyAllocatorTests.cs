namespace A08_MoneyAllocation.Tests;

public class MoneyAllocatorTests
{
    [Fact]
    public void SplitsRemainderCentsToEarliestPartsAndPreservesTotal()
    {
        var shares = MoneyAllocator.Allocate(100, 3);

        Assert.Equal(new long[] { 34, 33, 33 }, shares);
        Assert.Equal(100, shares.Sum());
    }
}
