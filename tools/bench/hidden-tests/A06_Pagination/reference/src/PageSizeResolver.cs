namespace A06_Pagination;

public static class PageSizeResolver
{
    public const int MaxPageSize = 100;

    public static int Resolve(int requestedPageSize) =>
        Math.Min(requestedPageSize, MaxPageSize);
}
