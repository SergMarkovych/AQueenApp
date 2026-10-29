using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

public static class RuleOfTwo
{
    private const ActionCapability ExternalState =
        ActionCapability.ChangesExternalState | ActionCapability.Network | ActionCapability.WritesOutsideWorkspace;

    public static bool IsViolated(
        ExecutionContract contract,
        IReadOnlyDictionary<ActionKind, ActionCapability> capabilities,
        out string detail)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(capabilities);
        detail = null;

        var actions = contract.AllowedActions ?? [];
        var granted = ActionCapabilityTable.Granted(actions, capabilities);
        var grantsAllThree = (granted & ActionCapability.ReadsUntrustedInput) != ActionCapability.None
            && (granted & ActionCapability.AccessesSensitiveSystems) != ActionCapability.None
            && (granted & ExternalState) != ActionCapability.None;
        if (!grantsAllThree)
        {
            return false;
        }

        var gated = contract.HumanGatePolicy?.RequireApprovalFor ?? [];
        var ungated = actions
            .Where(a => IsStateChanging(a, capabilities) && !ApprovalGating.IsGated(gated, a.Kind))
            .Select(a => a.Kind)
            .Distinct()
            .ToList();
        if (ungated.Count == 0)
        {
            return false;
        }

        detail = "contract grants all three of {reads untrusted input, accesses sensitive systems, "
            + "changes external state} without human-gate approval before every state-changing action "
            + $"(ungated: {string.Join(", ", ungated)}) — Rule of Two, M1 §6.1";
        return true;
    }

    public static bool IsStateChanging(ActionDescriptor action, IReadOnlyDictionary<ActionKind, ActionCapability> capabilities)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.ToolClass == ToolClass.Write
            || (ActionCapabilityTable.Of(action.Kind, capabilities) & ExternalState) != ActionCapability.None;
    }
}
