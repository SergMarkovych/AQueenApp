namespace A06_Pagination;

public static class OffsetCalculator
{
    public static int Offset(int oneBasedPage, int pageSize) =>
        oneBasedPage * pageSize;
}
