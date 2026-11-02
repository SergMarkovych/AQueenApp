using AQueen.Types.Contracts;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Runtime;

// The Action Sandbox boundary: every Ant action goes through this dispatcher.
// Implementations must apply the four ordered checks in
// docs/03-runtime-security.md §10.1 (allowed kind, schema, bounds, forbidden)
// before invoking any handler. Failures throw ContractViolationException.
public interface IActionDispatcher
{
    Task<ActionResult> DispatchAsync(
        AgentAction action,
        ExecutionContract contract,
        CancellationToken ct);

    // ADR-0025 AD-1: testEdits is the run-start snapshot an add-only contract's writes are judged
    // against (null when there is none). An implementation that ignores it judges every write
    // as if there were none, so no test-root path counts as new.
    Task<ActionResult> DispatchAsync(
        AgentAction action,
        ExecutionContract contract,
        TestEditSnapshot testEdits,
        CancellationToken ct)
        => DispatchAsync(action, contract, ct);
}
