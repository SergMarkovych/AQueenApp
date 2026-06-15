namespace A17_TimeZoneOffset.Tests;

public class ConversionPolicyTests
{
    [Fact]
    public void ConvertsUtcToLocalWallClockWithDaylightSaving()
    {
        var rules = new ZoneRules("Test/Eastern", baseOffsetHours: -5, observesDst: true);
        var utc = new DateTime(2026, 6, 14, 12, 0, 0, DateTimeKind.Utc);

        var local = ConversionPolicy.ToLocalWallClock(utc, rules, isDaylightSaving: true);

        Assert.Equal(new DateTime(2026, 6, 14, 8, 0, 0), local);
    }
}
