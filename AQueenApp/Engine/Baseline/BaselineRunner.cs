using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Baseline;

// AB#554: the ungoverned orchestrator for the "A-prime" baseline — the sibling of
// Queen with EVERY governance stage removed. Queen runs validate -> persist ->
// ant -> reference-tests -> domain-verification -> patching -> diff -> Critic ->
// SemanticGrader -> outcome -> Healer. BaselineRunner runs ONLY:
//   1. build the lean contract (BaselineContractBuilder)
//   2. persist the contract (audit)
//   3. run BaselineAnt
//   4. diff snapshot (audit)
//   5. synthesize an Outcome from the raw ant result (NO Critic verdict, NO
//      semantic grade, NO reference-test patching)
//   6. persist the outcome
//
// STRUCTURAL PROOF that governance is off: this ctor references NO governance
// service (no Critic, ReferenceTestsRunner, DomainVerificationRunner,
// SemanticGrader, Healer, ContractValidator). The absence is the guarantee — a
// future edit that wanted a governance step would have to inject the service,
// which a test asserts against by construction. The phase recorder (AB#812) is
// observational progress for the UI, not governance — it gates nothing.
//
// This is also the decoupling seam AB#527 (naked baseline) will consume.
public sealed class BaselineRunner
{
    private readonly BaselineContractBuilder _contractBuilder;
    private readonly BaselineAnt _ant;
    private readonly RunStore _runStore;
    private readonly IDiffSnapshotter _diffSnapshotter;
    private readonly IRunPhaseRecorder _phaseRecorder;

    public BaselineRunner(
        BaselineContractBuilder contractBuilder,
        BaselineAnt ant,
        RunStore runStore,
        IDiffSnapshotter diffSnapshotter,
        IRunPhaseRecorder phaseRecorder)
    {
        ArgumentNullException.ThrowIfNull(contractBuilder);
        ArgumentNullException.ThrowIfNull(ant);
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(diffSnapshotter);
        ArgumentNullException.ThrowIfNull(phaseRecorder);
        _contractBuilder = contractBuilder;
        _ant = ant;
        _runStore = runStore;
        _diffSnapshotter = diffSnapshotter;
        _phaseRecorder = phaseRecorder;
    }

    public async Task<Outcome> RunAsync(Ulid runId, string goal, string workingDir, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        _phaseRecorder.Enter(runId, RunPhase.Planning);
        var contract = _contractBuilder.Build(goal, workingDir, runId);

        // No ContractValidator gate (AB#530's validate_before_execute is governance).
        // Persist the contract purely for audit symmetry with a governed run.
        await _runStore.WriteContractAsync(contract, ct).ConfigureAwait(false);

        // AB#746: null recall by construction — the A-prime baseline must never see
        // cross-run memory (see BaselineAnt.RunAsync).
        _phaseRecorder.Enter(runId, RunPhase.Acting);
        var antResult = await _ant.RunAsync(contract, recall: null, ct).ConfigureAwait(false);

        // Diff snapshot is observational audit only (no Critic consumes it here).
        _phaseRecorder.Enter(runId, RunPhase.Diff);
        var diffSnapshot = _diffSnapshotter.Compute(runId, antResult.Ledger);
        await _runStore.WriteDiffSnapshotAsync(diffSnapshot, ct).ConfigureAwait(false);

        // The outcome reflects the RAW ant result. The Critic verdict and semantic
        // grade are governance artifacts that do not run for A-prime; the Outcome
        // record still requires the fields, so they carry inert "not graded" values:
        // CriticVerdict.Pass is the un-reviewed default (no Critic ran to lower it)
        // and CriticNotes records that explicitly. SemanticGrade stays null.
        var outcome = new Outcome(
            RunId: runId,
            ContractId: contract.ContractId,
            TaskId: contract.TaskId,
            Result: antResult.Result,
            TotalSteps: antResult.TotalSteps,
            TotalDurationMs: antResult.TotalDurationMs,
            TotalUsage: antResult.TotalUsage,
            SuccessCriteria: antResult.SuccessCriteria,
            CriticVerdict: CriticVerdict.Pass,
            CriticNotes: "a-prime baseline: ungoverned run; no Critic review performed.",
            FailureHandling: antResult.FailureHandling,
            SemanticGrade: null,
            SemanticGradeNotes: null);

        await _runStore.WriteOutcomeAsync(outcome, ct).ConfigureAwait(false);

        // No Healer dispatch on failure — A-prime does not repair.
        return outcome;
    }
}
