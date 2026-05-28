using AQueen.Types.Contracts;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Runtime;

// Human-in-the-loop approval seam (T7 / AB#226). The engine consults the gate
// BETWEEN deciding an action and dispatching it. The default-OFF policy lives in
// the caller (IdeAnt checks config first); the gate itself answers the question
// "may THIS action proceed?" for actions the caller has decided to gate.
//
// Fail-closed is the contract: any outcome other than an explicit human
// confirmation — denial, timeout, transport failure, or exception — MUST map to
// Approved == false. Implementations never throw to the caller; a failure to
// reach the human is itself a denial.
public interface IApprovalGate
{
    Task<ApprovalDecision> RequestAsync(AgentAction action, ExecutionContract contract, CancellationToken ct);
}

// approved(bool) + reason. Reason is an audit string recorded in the ledger
// (e.g. "approved by human", "approval_denied", "approval_timeout",
// "approval_error: <message>").
public sealed record ApprovalDecision(bool Approved, string Reason)
{
    public static ApprovalDecision Allow(string reason) => new(true, reason);

    public static ApprovalDecision Deny(string reason) => new(false, reason);
}

// Default gate when no Comms-backed gate is wired (and the contract IdeAnt
// constructor used by tests). It approves everything — but it is never reached
// unless the caller has decided an action requires approval, which only happens
// when ApprovalOptions configures gating on. With gating off (the default) the
// caller never calls the gate at all, so this pass-through preserves the
// original no-gate behavior for all existing tests.
public sealed class AllowAllApprovalGate : IApprovalGate
{
    public Task<ApprovalDecision> RequestAsync(AgentAction action, ExecutionContract contract, CancellationToken ct)
        => Task.FromResult(ApprovalDecision.Allow("approval gate not configured; default allow"));
}
