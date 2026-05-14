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
}
