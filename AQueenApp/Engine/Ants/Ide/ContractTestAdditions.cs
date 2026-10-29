using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Ants.Ide;

// ADR-0025: whether the sealed contract lets the run add a new test file, read from what the
// sandbox will enforce: create_file is allowed and bounded to a path under tests/, no forbidden
// action blocks it there, and no failure condition or criterion freezes it.
internal static class ContractTestAdditions
{
    private const string NewTestProbe = "tests/AQueenNewTestProbe.cs";

    public static bool Allowed(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var create = contract.AllowedActions.FirstOrDefault(a => a.Kind == ActionKind.CreateFile);
        if (create is null || !create.Bounded.OfType<PathGlobBound>().All(b => GlobMatcher.Matches(NewTestProbe, b.Pattern)))
        {
            return false;
        }

        var probe = new AgentAction(ActionKind.CreateFile, JsonSerializer.SerializeToElement(new JsonObject { ["path"] = NewTestProbe }));
        return !contract.ForbiddenActions.Any(f => ActionDispatcher.MatchesForbidden(probe, f))
            && !contract.FailureConditions.Any(c => Freezes(c.Trigger))
            && !contract.SuccessCriteria.Any(c => Freezes(c.Check));
    }

    private static bool Freezes(CheckSpec check)
        => check is FileUnchangedCheck unchanged && GlobMatcher.Matches(NewTestProbe, unchanged.Glob);
}
