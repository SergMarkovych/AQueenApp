using System.Text.Json;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Deliberation;

// Top-level orchestrator. Authorises a run, drives Planner -> Ant -> Critic,
// writes contract.json + outcome.json/outcome.md, runs the Healer on failure,
// and surfaces the final Outcome to the caller (the HTTP RunFacade in Phase D).
public sealed class Queen
{
    private readonly Planner _planner;
    private readonly Critic _critic;
    private readonly Healer _healer;
    private readonly IExecutionAnt _ant;
    private readonly RunStore _runStore;
    private readonly IDiffSnapshotter _diffSnapshotter;
    private readonly SemanticGrader _semanticGrader;
    private readonly IReferenceTestsRunner _referenceTestsRunner;

    // v1 has one Ant type; IdeAnt is injected directly. Routing logic (the King
    // role per ADR-0004) becomes a separate component when a second Ant ships.
    public Queen(Planner planner, Critic critic, Healer healer, IExecutionAnt ant, RunStore runStore, IDiffSnapshotter diffSnapshotter, SemanticGrader semanticGrader, IReferenceTestsRunner referenceTestsRunner)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(critic);
        ArgumentNullException.ThrowIfNull(healer);
        ArgumentNullException.ThrowIfNull(ant);
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(diffSnapshotter);
        ArgumentNullException.ThrowIfNull(semanticGrader);
        ArgumentNullException.ThrowIfNull(referenceTestsRunner);
        _planner = planner;
        _critic = critic;
        _healer = healer;
        _ant = ant;
        _runStore = runStore;
        _diffSnapshotter = diffSnapshotter;
        _semanticGrader = semanticGrader;
        _referenceTestsRunner = referenceTestsRunner;
    }

    // The runId is supplied by the caller (the HTTP layer registers a run and
    // returns its id before execution begins, so 202 responses carry the id).
    public async Task<Outcome> RunAsync(Ulid runId, string goal, string workingDir, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        // Deliberation: produce and seal the contract.
        var contract = _planner.Plan(goal, workingDir, runId);
        await _runStore.WriteContractAsync(contract, ct).ConfigureAwait(false);

        // Runtime adaptive execution: the Ant runs the loop and writes the ledger.
        var antResult = await _ant.RunAsync(contract, ct).ConfigureAwait(false);

        // Phase 2 of ADR-0010: for contracts with ReferenceTestsCheck
        // criteria, materialize the hidden test set into workingDir/tests/
        // and run them. No-op for contracts without reference tests.
        // Runs BEFORE the Critic so the Critic sees the truth-grade results.
        var augmentedCriteria = await _referenceTestsRunner
            .RunAsync(contract, antResult.SuccessCriteria, ct)
            .ConfigureAwait(false);

        // The reference-tests outcome flips the mechanical result in both
        // directions. Two cases below.
        var finalResult = antResult.Result;
        var finalFailureHandling = antResult.FailureHandling;
        if (finalResult == OutcomeResult.Success
            && augmentedCriteria.Any(c => c.Status == CriterionStatus.Fail))
        {
            // Direction 1: Ant said Success but ref-tests failed. Demote.
            // ADR-0010 mechanical-truth-end-to-end: the Healer must respond
            // to reference-test failures the same way it responds to
            // Ant-detected failures. The Ant returned no FailureHandling
            // because its own loop succeeded — synthesize one here so the
            // bottom-of-function Healer dispatch fires.
            finalResult = OutcomeResult.Failure;
            finalFailureHandling ??= SynthesizeReferenceTestFailure(antResult.Ledger, augmentedCriteria);
        }
        else if (finalResult == OutcomeResult.Failure
            && augmentedCriteria.Count > 0
            && augmentedCriteria.All(c => c.Status == CriterionStatus.Pass)
            && IsCriteriaDrivenFailure(finalFailureHandling))
        {
            // Direction 2 (AB#45): Ant returned Failure because its in-loop
            // CriteriaEvaluator can't evaluate ReferenceTestsCheck —
            // CriteriaEvaluator.Passes returns false for non-ExitCode /
            // non-FileUnchanged check kinds, so AllPass(criteria) is always
            // false when a ReferenceTestsCheck is in the success set. The
            // agent text-stops → Stop(VerificationFailed) → result=Failure.
            // ReferenceTestsRunner subsequently materializes the hidden suite
            // and confirms every criterion passes. The truth source has
            // spoken; promote to Success and drop the spurious FailureHandling.
            // Gated to VerificationFailed: genuine failures (contract
            // violation, timeout, budget exhaustion) still stand.
            finalResult = OutcomeResult.Success;
            finalFailureHandling = null;
        }

        // Repair & learning: the Critic reviews the ledger. Verdict has a
        // mechanical floor derived from the (augmented) result + success
        // criteria; the Critic LLM may escalate but cannot lower it.
        var (verdict, notes) = await _critic
            .ReviewAsync(contract, antResult.Ledger, finalResult, augmentedCriteria, ct)
            .ConfigureAwait(false);

        // Phase 1 of ADR-0009: snapshot the working-dir diff. Computed from
        // the ledger's edit_file actions; last-write-wins per path. Written
        // even when the run failed.
        var diffSnapshot = _diffSnapshotter.Compute(runId, antResult.Ledger);
        await _runStore.WriteDiffSnapshotAsync(diffSnapshot, ct).ConfigureAwait(false);

        // Phase 2 of ADR-0009: observational semantic grade. Runs only when
        // there's a diff to grade and the mechanical floor is Success — we
        // don't burn an LLM call grading a no-op or a confirmed-failed run.
        // Returns null when skipped; Outcome.SemanticGrade stays null in JSON.
        SemanticGrade? semanticGrade = null;
        string? semanticGradeNotes = null;
        if (diffSnapshot.Entries.Count > 0 && finalResult == OutcomeResult.Success)
        {
            var graded = await _semanticGrader.GradeAsync(contract, diffSnapshot, ct).ConfigureAwait(false);
            if (graded is { } g)
            {
                semanticGrade = g.Grade;
                semanticGradeNotes = g.Notes;
            }
        }

        var outcome = new Outcome(
            RunId: runId,
            ContractId: contract.ContractId,
            TaskId: contract.TaskId,
            Result: finalResult,
            TotalSteps: antResult.TotalSteps,
            TotalDurationMs: antResult.TotalDurationMs,
            TotalUsage: antResult.TotalUsage,
            SuccessCriteria: augmentedCriteria,
            CriticVerdict: verdict,
            CriticNotes: notes,
            FailureHandling: finalFailureHandling,
            SemanticGrade: semanticGrade,
            SemanticGradeNotes: semanticGradeNotes);

        await _runStore.WriteOutcomeAsync(outcome, ct).ConfigureAwait(false);

        if (finalFailureHandling is { } failure)
        {
            await _healer.HandleAsync(failure, contract, ct).ConfigureAwait(false);
        }

        return outcome;
    }

    // AB#45: only promote Failure→Success when the failure was driven by
    // in-loop criteria evaluation (the ReferenceTestsCheck-always-false
    // bug at CriteriaEvaluator.cs:78). Genuine failures — contract
    // violations, exhausted budgets, max-steps, timeouts, model errors —
    // are not eligible for promotion no matter what ref-tests subsequently
    // report. Treat absent FailureHandling as "Ant returned Failure with
    // no diagnostic context" → conservatively NOT promotable; we only
    // promote when we can attribute the failure to the known-cause path.
    internal static bool IsCriteriaDrivenFailure(FailureHandling? failureHandling)
        => failureHandling is { StopCondition: StopCondition.VerificationFailed };

    // Synthesize a FailureHandling for the reference-test failure path.
    // Extracted as a static helper so AB#35's behavior can be unit-tested
    // without spinning up the full Queen + dependency graph. Per ADR-0010,
    // reference-test failures are mechanically-truthful failures and the
    // Healer must see them — the Ant won't emit FailureHandling because
    // its own in-loop verification passed.
    internal static FailureHandling SynthesizeReferenceTestFailure(
        IReadOnlyList<ExecutionLedgerEntry> ledger,
        IReadOnlyList<CriterionResult> augmentedCriteria)
    {
        var failedIds = augmentedCriteria
            .Where(c => c.Status == CriterionStatus.Fail)
            .Select(c => c.CriterionId)
            .ToList();
        var observationPayload = JsonDocument.Parse(
            JsonSerializer.Serialize(new { failedCriteria = failedIds })).RootElement;
        return new FailureHandling(
            StopCondition: StopCondition.VerificationFailed,
            CapturedObservedState: new Observation("v1-reference-tests-failure", observationPayload),
            LastActions: [],
            VerificationFailure: null,
            EnvironmentSnapshotRef: string.Empty,
            LedgerRefs: ledger.Select(e => e.EntryId).ToList(),
            EscalationTarget: "queen",
            HealerCandidate: true);
    }
}
