using AQueen.Types.Contracts;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Repair;

// Phase 2 of ADR-0010. After the IdeAnt's loop finishes but before the
// Critic runs, this service materializes any ReferenceTestsCheck-bearing
// success criteria: copies the hidden test set into the working
// directory, runs the configured command, and returns an updated
// criterion-results list reflecting the truth (AB#863: every listed test ran
// and passed, not the exit code alone).
//
// For contracts without any ReferenceTestsCheck criteria the runner is
// a no-op pass-through.
//
// The runner runs ONCE at run end. The agent's in-loop verification
// (CriteriaEvaluator) is unchanged — it continues to handle ExitCodeCheck
// and FileUnchangedCheck mid-loop.
public interface IReferenceTestsRunner
{
    Task<IReadOnlyList<CriterionResult>> RunAsync(
        ExecutionContract contract,
        IReadOnlyList<CriterionResult> antCriteriaResults,
        CancellationToken ct);
}
