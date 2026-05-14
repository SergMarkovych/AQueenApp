using AQueen.Types;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Repair;

namespace AQueen.App.Engine.Deliberation;

// Top-level orchestrator. Authorises a run, drives Planner -> Ant -> Critic,
// writes contract.json and outcome.json/outcome.md, surfaces the final
// Outcome to the caller.
//
// Real implementation lands in Phase 3.
public sealed class Queen
{
    private readonly Planner _planner;
    private readonly Critic _critic;
    private readonly Healer _healer;
    private readonly IExecutionAnt _ant;

    // v1 has one Ant type; IdeAnt is passed directly. Routing logic
    // (the King role per ADR-0004) becomes a separate component when a
    // second Ant type ships.
    public Queen(Planner planner, Critic critic, Healer healer, IExecutionAnt ant)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(critic);
        ArgumentNullException.ThrowIfNull(healer);
        ArgumentNullException.ThrowIfNull(ant);
        _planner = planner;
        _critic = critic;
        _healer = healer;
        _ant = ant;
    }

    public Task<Outcome> RunAsync(string goal, CancellationToken ct)
        => throw new NotImplementedException(
            "Queen.RunAsync lands in Phase 3. Sequences Planner -> Ant -> Critic, "
            + "writes outcome to runs/<runId>/.");
}
