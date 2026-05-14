using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Ants;

// Execution Ant runs the local observe-decide-act-verify loop inside an
// ExecutionContract. Writes ledger entries to disk; returns an AntRunResult
// (run-level result + stats + in-memory ledger).
//
// v1 has one Ant type (IDE Ant); routing is hardcoded inside the Queen.
// When >= 2 Ant types exist a router / dispatch component (and likely a
// Supports property here) gets extracted — see ADR-0004 trigger conditions.
public interface IExecutionAnt
{
    Task<AntRunResult> RunAsync(ExecutionContract contract, CancellationToken ct);
}
