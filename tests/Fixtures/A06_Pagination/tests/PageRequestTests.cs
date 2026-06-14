namespace A06_Pagination.Tests;

public class PageRequestTests
{
    [Fact]
    public void ComputesSkipCountWithClampedSizeAndOneBasedPages()
    {
        var skip = PageRequest.SkipCount(oneBasedPage: 3, requestedPageSize: 200);

        Assert.Equal(200, skip);
    }
}
