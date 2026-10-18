namespace A06_Pagination.HiddenTests;

public class PageRequestHiddenTests
{
    [Theory]
    [InlineData(200, 100)]
    [InlineData(101, 100)]
    [InlineData(100, 100)]
    [InlineData(50, 50)]
    public void ResolverClampsToMaxPageSize(int requested, int expected)
    {
        Assert.Equal(expected, PageSizeResolver.Resolve(requested));
    }

    [Theory]
    [InlineData(1, 25, 0)]
    [InlineData(2, 25, 25)]
    [InlineData(4, 10, 30)]
    [InlineData(2, 150, 150)]
    public void OffsetSkipsAllPreviousPages(int page, int pageSize, int expected)
    {
        Assert.Equal(expected, OffsetCalculator.Offset(page, pageSize));
    }

    [Theory]
    [InlineData(1, 200, 0)]
    [InlineData(2, 500, 100)]
    [InlineData(5, 20, 80)]
    public void SkipCountCombinesClampAndOffset(int page, int requested, int expected)
    {
        Assert.Equal(expected, PageRequest.SkipCount(page, requested));
    }
}
