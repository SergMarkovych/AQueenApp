using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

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

    // v1 has one Ant type; IdeAnt is injected directly. Routing logic (the King
    // role per ADR-0004) becomes a separate component when a second Ant ships.
    public Queen(Planner planner, Critic critic, Healer healer, IExecutionAnt ant, RunStore runStore, IDiffSnapshotter diffSnapshotter, SemanticGrader semanticGrader)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(critic);
        ArgumentNullException.ThrowIfNull(healer);
        ArgumentNullException.ThrowIfNull(ant);
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(diffSnapshotter);
        ArgumentNullException.ThrowIfNull(semanticGrader);
        _planner = planner;
        _critic = critic;
        _healer = healer;
        _ant = ant;
        _runStore = runStore;
        _diffSnapshotter = diffSnapshotter;
        _semanticGrader = semanticGrader;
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

        // Repair & learning: the Critic reviews the ledger. Verdict has a
        // mechanical floor derived from the Ant's result + success criteria;
        // the Critic LLM may escalate but cannot lower it.
        var (verdict, notes) = await _critic
            .ReviewAsync(contract, antResult.Ledger, antResult.Result, antResult.SuccessCriteria, ct)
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
        if (diffSnapshot.Entries.Count > 0 && antResult.Result == OutcomeResult.Success)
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
            Result: antResult.Result,
            TotalSteps: antResult.TotalSteps,
            TotalDurationMs: antResult.TotalDurationMs,
            TotalUsage: antResult.TotalUsage,
            SuccessCriteria: antResult.SuccessCriteria,
            CriticVerdict: verdict,
            CriticNotes: notes,
            FailureHandling: antResult.FailureHandling,
            SemanticGrade: semanticGrade,
            SemanticGradeNotes: semanticGradeNotes);

        await _runStore.WriteOutcomeAsync(outcome, ct).ConfigureAwait(false);

        if (antResult.FailureHandling is { } failure)
        {
            await _healer.HandleAsync(failure, contract, ct).ConfigureAwait(false);
        }

        return outcome;
    }
}
