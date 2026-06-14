namespace A06_Pagination;

public static class PageRequest
{
    public static int SkipCount(int oneBasedPage, int requestedPageSize)
    {
        var pageSize = PageSizeResolver.Resolve(requestedPageSize);
        return OffsetCalculator.Offset(oneBasedPage, pageSize);
    }
}
