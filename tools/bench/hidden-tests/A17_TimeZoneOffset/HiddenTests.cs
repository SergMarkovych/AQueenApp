namespace A17_TimeZoneOffset.HiddenTests;

public class ConversionPolicyHiddenTests
{
    [Theory]
    [InlineData(-5, true, true, -4)]
    [InlineData(-5, true, false, -5)]
    [InlineData(-5, false, true, -5)]
    [InlineData(1, true, true, 2)]
    [InlineData(0, true, true, 1)]
    public void TotalOffsetAddsSavingDuringDst(int baseOffset, bool observesDst, bool isDst, int expected)
    {
        var rules = new ZoneRules("Test/Zone", baseOffset, observesDst);

        Assert.Equal(expected, OffsetCalculator.TotalOffsetHours(rules, isDst));
    }

    [Fact]
    public void ConvertsWestOfUtcWithoutDst()
    {
        var rules = new ZoneRules("Test/Eastern", baseOffsetHours: -5, observesDst: true);
        var utc = new DateTime(2026, 1, 14, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateTime(2026, 1, 14, 7, 0, 0), ConversionPolicy.ToLocalWallClock(utc, rules, isDaylightSaving: false));
    }

    [Fact]
    public void ConvertsEastOfUtcWithDst()
    {
        var rules = new ZoneRules("Test/Central-Europe", baseOffsetHours: 1, observesDst: true);
        var utc = new DateTime(2026, 6, 14, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateTime(2026, 6, 14, 14, 0, 0), ConversionPolicy.ToLocalWallClock(utc, rules, isDaylightSaving: true));
    }

    [Fact]
    public void ZoneWithoutDstIgnoresDaylightFlag()
    {
        var rules = new ZoneRules("Test/Fixed", baseOffsetHours: 3, observesDst: false);
        var utc = new DateTime(2026, 6, 14, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateTime(2026, 6, 14, 15, 0, 0), ConversionPolicy.ToLocalWallClock(utc, rules, isDaylightSaving: true));
    }

    [Fact]
    public void ConversionCanCrossMidnight()
    {
        var rules = new ZoneRules("Test/Eastern", baseOffsetHours: -5, observesDst: true);
        var utc = new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateTime(2025, 12, 31, 21, 0, 0), ConversionPolicy.ToLocalWallClock(utc, rules, isDaylightSaving: false));
    }
}
