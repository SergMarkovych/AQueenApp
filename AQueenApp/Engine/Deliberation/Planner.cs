using AQueen.Types.Contracts;
using AQueen.App.Engine.ModelGateway;

namespace AQueen.App.Engine.Deliberation;

// Decomposes a goal into a task; constructs an ExecutionContract; selects the
// Execution Ant. At v1, Planner also carries the King role's dispatch
// responsibility per ADR-0004.
//
// Real implementation lands in Phase 3.
public sealed class Planner
{
    private readonly IModelGateway _gateway;

    public Planner(IModelGateway gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
    }

    public Task<ExecutionContract> PlanAsync(string goal, CancellationToken ct)
        => throw new NotImplementedException(
            "Planner.PlanAsync lands in Phase 3. Produces a sealed ExecutionContract "
            + "and selects the IdeAnt for v1 (per ADR-0004).");
}
