namespace A17_TimeZoneOffset;

public static class OffsetCalculator
{
    public static int TotalOffsetHours(ZoneRules rules, bool isDaylightSaving)
    {
        var offset = rules.BaseOffsetHours;
        if (rules.ObservesDst && isDaylightSaving)
        {
            offset -= rules.DstSavingHours;
        }

        return offset;
    }
}
