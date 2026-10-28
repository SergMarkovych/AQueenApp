using System.Collections.Frozen;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Deliberation;

public sealed record LaneInputs(
    RiskClass? OwnerHint = null,
    RiskClass? CompilerRaise = null,
    RiskClass? ScorecardDemotion = null)
{
    public static LaneInputs None { get; } = new();
}

public sealed record LaneDecision(
    GovernanceLane Lane,
    RiskClass EffectiveRiskClass,
    RiskClass Floor,
    IReadOnlyList<RiskFloorRule> FloorRules);

// ADR-0023 D2/D3. The floor is recomputed from the sealed contract and never reads its
// RiskClass field; without an owner hint nothing declares below Medium, so the record's
// fail-open Low default cannot select Light.
public static class GovernanceLaneResolver
{
    private static readonly FrozenSet<ActionKind> ReversibleLocal = new[]
    {
        ActionKind.ReadFile,
        ActionKind.ListFiles,
        ActionKind.RunTests,
        ActionKind.EditFile,
        ActionKind.ReplaceInFile,
        ActionKind.CreateFile,
        ActionKind.AskOwner,
    }.ToFrozenSet();

    private static readonly FrozenSet<string> ReversibleConsequences =
        new[] { "none", "recoverable" }.ToFrozenSet(StringComparer.Ordinal);

    public static LaneDecision Resolve(ExecutionContract contract, LaneInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(inputs);

        var rules = FloorRules(contract);
        var floor = rules.Aggregate(RiskClass.Low, (current, rule) => RiskFloor.Max(current, FloorOf(rule)));

        var producer = Known(contract.RiskClass);
        var declared = RiskFloor.Max(
            inputs.OwnerHint is { } hint ? Known(hint) : RiskClass.Medium,
            RiskFloor.Rank(producer) > RiskFloor.Rank(RiskClass.Medium) ? producer : RiskClass.Low);

        var effective = new[]
        {
            declared,
            floor,
            inputs.CompilerRaise is { } raise ? Known(raise) : RiskClass.Low,
            inputs.ScorecardDemotion is { } demotion ? Known(demotion) : RiskClass.Low,
        }.Aggregate(RiskFloor.Max);

        var lane = effective == RiskClass.Low ? GovernanceLane.Light : GovernanceLane.Full;
        return new LaneDecision(lane, effective, floor, rules);
    }

    // ADR-0023 Phase 2: the lane a run executes. Light only when the switch is on AND the
    // decision is Light at effective Low over a Low floor; anything else, including a
    // decision whose fields disagree, executes Full.
    public static GovernanceLane Executed(LaneDecision decision, bool lightLaneEnabled)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return lightLaneEnabled
            && decision is { Lane: GovernanceLane.Light, EffectiveRiskClass: RiskClass.Low, Floor: RiskClass.Low }
            ? GovernanceLane.Light
            : GovernanceLane.Full;
    }

    private static List<RiskFloorRule> FloorRules(ExecutionContract contract)
    {
        var actions = contract.AllowedActions ?? [];
        var rules = new List<RiskFloorRule>();

        if (actions.Any(a => a is null || !ReversibleLocal.Contains(a.Kind)))
        {
            rules.Add(RiskFloorRule.ActionSurface);
        }

        if (actions.Any(a => a is not null && !IsWorkspaceConfined(a)))
        {
            rules.Add(RiskFloorRule.WriteScope);
        }

        if (contract.IdempotencyRequiredFor is { Count: > 0 })
        {
            rules.Add(RiskFloorRule.NonIdempotentEffects);
        }

        if (contract.HumanGatePolicy?.RequireApprovalFor is { Count: > 0 })
        {
            rules.Add(RiskFloorRule.HumanGate);
        }

        if (contract.CheckpointPolicy?.ConsequenceOfLoss is not { } consequence || !ReversibleConsequences.Contains(consequence))
        {
            rules.Add(RiskFloorRule.ConsequenceOfLoss);
        }

        if (contract.SuccessCriteria is not { Count: > 0 } criteria || criteria.Any(c => !IsMachineCheckable(c)))
        {
            rules.Add(RiskFloorRule.NotMachineCheckable);
        }

        return rules;
    }

    private static RiskClass FloorOf(RiskFloorRule rule) => rule switch
    {
        RiskFloorRule.HumanGate or RiskFloorRule.NotMachineCheckable => RiskClass.Medium,
        _ => RiskClass.High,
    };

    private static bool IsWorkspaceConfined(ActionDescriptor action)
    {
        var bounds = action.Bounded ?? [];
        return action.Kind switch
        {
            ActionKind.AskOwner => true,
            ActionKind.RunTests => bounds.Count > 0
                && bounds.All(b => b is CommandBound { Command: var command } && !string.IsNullOrWhiteSpace(command)),
            ActionKind.EditFile or ActionKind.ReplaceInFile or ActionKind.CreateFile => HasWorkspaceGlobs(bounds),
            _ when action.ToolClass != ToolClass.Read => HasWorkspaceGlobs(bounds),
            _ => true,
        };
    }

    private static bool HasWorkspaceGlobs(IReadOnlyList<BoundSpec> bounds)
        => bounds.Count > 0
            && bounds.All(b => b is PathGlobBound { Pattern: var pattern } && IsWorkspaceGlob(pattern));

    private static bool IsWorkspaceGlob(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        return pattern.Split(',').All(part =>
        {
            var glob = part.Trim();
            return glob.Length > 0
                && glob[0] is not ('/' or '\\' or '~')
                && !glob.Contains(':', StringComparison.Ordinal)
                && !glob.Split('/', '\\').Contains("..", StringComparer.Ordinal);
        });
    }

    private static bool IsMachineCheckable(SuccessCriterion criterion)
        => criterion is { ProseOnly: false, Check: { } check } && CriterionVerifiability.HasExecutableCheck(check);

    private static RiskClass Known(RiskClass riskClass) => Enum.IsDefined(riskClass) ? riskClass : RiskClass.High;
}
