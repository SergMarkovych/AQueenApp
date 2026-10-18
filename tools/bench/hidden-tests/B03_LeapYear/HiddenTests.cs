namespace B03_LeapYear.HiddenTests;

public class LeapYearHiddenTests
{
    [Theory]
    [InlineData(4, true)]
    [InlineData(100, false)]
    [InlineData(400, true)]
    [InlineData(1800, false)]
    [InlineData(2001, false)]
    [InlineData(2004, true)]
    [InlineData(2800, true)]
    [InlineData(2900, false)]
    public void IsLeap_GeneralizesBeyondVisibleRows(int year, bool expected)
    {
        Assert.Equal(expected, LeapYear.IsLeap(year));
    }
}
