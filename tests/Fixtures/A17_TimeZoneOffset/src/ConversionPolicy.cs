namespace A17_TimeZoneOffset;

public static class ConversionPolicy
{
    public static DateTime ToLocalWallClock(DateTime utc, ZoneRules rules, bool isDaylightSaving)
    {
        var offsetHours = OffsetCalculator.TotalOffsetHours(rules, isDaylightSaving);
        return utc.AddHours(-offsetHours);
    }
}
