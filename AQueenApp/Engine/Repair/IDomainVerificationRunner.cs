using AQueen.Types.Contracts;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Repair;

// Phase 2 of ADR-0011 (domain-pack extension API). After the Ant's loop
// finishes and the ReferenceTestsRunner has run, this service augments any
// SuccessCriterion carrying a DomainCheck: it routes each by DomainId to the
// registered IDomainVerificationEvaluator and folds the evaluator's verdict
// back into the criterion-results list.
//
// For contracts without any DomainCheck criteria the runner is a no-op
// pass-through. It runs ONCE at run end, AFTER the ReferenceTestsRunner and
// BEFORE the Critic, so domain verdicts flow into patching + Critic + Outcome.
//
// The engine never inspects DomainCheck.Params — routing is by DomainId
// string only; all domain semantics live in the evaluator.
public interface IDomainVerificationRunner
{
    Task<IReadOnlyList<CriterionResult>> RunAsync(
        ExecutionContract contract,
        IReadOnlyList<CriterionResult> antCriteriaResults,
        IReadOnlyList<ExecutionLedgerEntry> ledger,
        CancellationToken ct);
}
