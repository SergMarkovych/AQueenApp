using AQueen.Types.Contracts;
using AQueen.Types.Memory;

namespace AQueen.App.Engine.Ants.Browser;

// Browser Ant exists as an IExecutionAnt implementation so the abstraction is
// proven, but it is deliberately unimplemented at v1. See docs/04-v0-plan.md §7
// ("Browser Ant exists ... throws NotImplementedException from RunAsync").
//
// Real implementation lands in Phase 5+ once IDE Ant has stressed the runtime
// loop end-to-end and the contract / ledger / sandbox surfaces are stable.
public sealed class BrowserAnt : IExecutionAnt
{
    public Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext? recall, CancellationToken ct)
        => throw new NotImplementedException(
            "Browser Ant is deliberately unimplemented at v1. "
            + "See docs/04-v0-plan.md §4 and §7, ADR-0001.");
}
