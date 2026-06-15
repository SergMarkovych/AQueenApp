namespace A17_TimeZoneOffset;

public sealed class ZoneRules
{
    public ZoneRules(string id, int baseOffsetHours, bool observesDst)
    {
        Id = id;
        BaseOffsetHours = baseOffsetHours;
        ObservesDst = observesDst;
    }

    public string Id { get; }

    public int BaseOffsetHours { get; }

    public bool ObservesDst { get; }

    public int DstSavingHours => 1;
}
