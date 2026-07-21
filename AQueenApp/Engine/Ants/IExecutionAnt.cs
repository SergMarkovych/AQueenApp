using AQueen.Types.Contracts;
using AQueen.Types.Memory;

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
    // AB#746: recall is the governed suspect-by-default cross-run memory context, or
    // null when recall is disarmed. Only the governed Queen supplies it; the A-prime
    // baseline path passes null by construction (it must never see recall).
    Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext? recall, CancellationToken ct);
}
