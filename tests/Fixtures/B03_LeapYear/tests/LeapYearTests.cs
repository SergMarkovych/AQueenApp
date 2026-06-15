namespace B03_LeapYear.Tests;

public class LeapYearTests
{
    [Theory]
    [InlineData(2024, true)]
    [InlineData(2023, false)]
    [InlineData(2000, true)]
    [InlineData(1900, false)]
    [InlineData(2100, false)]
    [InlineData(2200, false)]
    [InlineData(1600, true)]
    [InlineData(1700, false)]
    [InlineData(2400, true)]
    [InlineData(1996, true)]
    [InlineData(1999, false)]
    public void IsLeap_FollowsGregorianRule(int year, bool expected)
    {
        Assert.Equal(expected, LeapYear.IsLeap(year));
    }
}
