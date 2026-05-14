using AQueen.Types;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Ants;

// Execution Ant runs the local observe-decide-act-verify loop inside an
// ExecutionContract. Writes ledger entries; produces an Outcome.
//
// v1 has one Ant type (IDE Ant); routing is hardcoded inside the Queen.
// When ≥ 2 Ant types exist a router / dispatch component (and likely a
// Supports property here) gets extracted — see ADR-0004 trigger conditions.
public interface IExecutionAnt
{
    Task<Outcome> RunAsync(ExecutionContract contract, CancellationToken ct);
}
