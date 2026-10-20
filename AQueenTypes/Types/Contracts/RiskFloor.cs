using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

public static class RiskFloor
{
    private const ActionCapability HighRisk =
        ActionCapability.Network | ActionCapability.WritesOutsideWorkspace | ActionCapability.Destructive;

    public static RiskClass ForSurface(
        IEnumerable<ActionDescriptor> actions,
        IReadOnlyDictionary<ActionKind, ActionCapability> capabilities,
        ActionCapability forbidden)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var surface = actions.ToList();

        if (ForbiddenKinds(surface, capabilities, forbidden).Count > 0)
        {
            return RiskClass.Blocked;
        }

        return (ActionCapabilityTable.Granted(surface, capabilities) & HighRisk) != ActionCapability.None
            ? RiskClass.High
            : RiskClass.Medium;
    }

    public static IReadOnlyList<ActionKind> ForbiddenKinds(
        IEnumerable<ActionDescriptor> actions,
        IReadOnlyDictionary<ActionKind, ActionCapability> capabilities,
        ActionCapability forbidden)
    {
        ArgumentNullException.ThrowIfNull(actions);
        return actions
            .Where(a => (ActionCapabilityTable.Of(a.Kind, capabilities) & forbidden) != ActionCapability.None)
            .Select(a => a.Kind)
            .Distinct()
            .ToList();
    }

    public static RiskClass Effective(RiskClass policyFloor, RiskClass callerFloor, RiskClass? proposed)
    {
        var floor = Max(policyFloor, callerFloor);
        return proposed is { } p ? Max(floor, p) : floor;
    }

    public static RiskClass Max(RiskClass a, RiskClass b) => Rank(a) >= Rank(b) ? a : b;

    public static int Rank(RiskClass riskClass) => riskClass switch
    {
        RiskClass.Low => 0,
        RiskClass.Medium => 1,
        RiskClass.High => 2,
        RiskClass.Blocked => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(riskClass), riskClass, "unknown risk class"),
    };
}
