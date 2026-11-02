using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Ants.Ide;

// ADR-0025 D2 (AB#883): on an "Add a feature" run (ITestEditPolicy says AddOnlyInTestRoots) a write
// refused by one of the five feature-test rules goes back to the agent as a tool error instead of
// stopping the run. Every other rule, and these rules on any other run, still stop it. The
// conversion runs inside the journaled "action" activity, so the refusal is journaled like any
// action result and a resume replays it without dispatching. After MaxRefusals refusals the next
// one is not converted: the run stops, with CapRule and CapReason.
internal static class FeatureRefusals
{
    internal const int MaxRefusals = 3;

    internal const string CapRule = "repeated-refusals";

    internal const string CapReason = "stopped after repeated attempts to change frozen files";

    private const string ErrorPrefix = "refused (";

    internal static bool IsRecoverable(string rule)
        => rule is "frozen-test" or "frozen-build-config" or "test-hook" or "non-csharp-source" or "source-map";

    internal static bool AppliesTo(ITestEditPolicy policy, ExecutionContract contract)
        => policy is not null && policy.For(contract.RunId, TestEditPolicy.Frozen) == TestEditPolicy.AddOnlyInTestRoots;

    // The dispatch the "action" activity journals. refusalsLeft: the run has refused fewer than
    // MaxRefusals writes so far.
    internal static async Task<ActionResult> DispatchAsync(
        IActionDispatcher dispatcher,
        ITestEditPolicy policy,
        AgentAction action,
        ExecutionContract contract,
        TestEditSnapshot testEdits,
        bool refusalsLeft,
        CancellationToken ct)
    {
        try
        {
            return await dispatcher.DispatchAsync(action, contract, testEdits, ct).ConfigureAwait(false);
        }
        catch (ContractViolationException cve) when (refusalsLeft && IsRecoverable(cve.Rule) && AppliesTo(policy, contract))
        {
            return new ActionResult(
                ActionResultStatus.Error,
                JsonSerializer.SerializeToElement(new JsonObject { ["error"] = AgentMessage(cve) }),
                ErrorPrefix + cve.Rule + "): " + cve.Message,
                0);
        }
    }

    // True when cve, thrown out of the "action" activity, is a refusal past the cap.
    internal static bool IsCapped(ContractViolationException cve, int refusals, ITestEditPolicy policy, ExecutionContract contract)
        => refusals >= MaxRefusals && IsRecoverable(cve.Rule) && AppliesTo(policy, contract);

    // The rule a journaled action result was refused under; null when it was not refused.
    internal static string RuleOf(ActionResult result)
    {
        if (result is not { Status: ActionResultStatus.Error, Error: { } error } || !error.StartsWith(ErrorPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var end = error.IndexOf(')', ErrorPrefix.Length);
        var rule = end < 0 ? null : error[ErrorPrefix.Length..end];
        return rule is not null && IsRecoverable(rule) ? rule : null;
    }

    // The dispatcher's plain reason, with what to do instead where it does not already say.
    private static string AgentMessage(ContractViolationException cve)
    {
        var reason = cve.Message.TrimEnd();
        var instead = cve.Rule switch
        {
            "frozen-build-config" => " Leave it as it is and make the change in the code.",
            "test-hook" => " Put that code in a new test file there instead.",
            "non-csharp-source" => " Write the change in C# instead.",
            "source-map" => " Write the code without the directive.",
            _ => string.Empty,
        };
        return "Not allowed: " + reason + instead;
    }
}
