using AQueen.Types.Contracts;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 D1 (AB#875): the per-test red-then-green proof of an "Add a feature" run. The one
// place that decides whether a run is proven this way; IdeAnt asks it once per run and calls it
// when the run would succeed. No model is called anywhere in it. Singleton: stateless over its
// dependencies; per-run state (the memo of test runs) travels in the request.
public interface IFeatureProof
{
    // True for an "Add a feature" run while FeatureTasks:Enabled is on whose contract lets it add
    // tests (ITestEditPolicy.AllowsNewTests). False for every other run: they get no proof step.
    bool AppliesTo(ExecutionContract contract);

    // The criteria the agent must map new tests to: the producer-visible machine criteria that
    // run a test command, other than the old-suite check; when there is none, the old-suite
    // check itself stands for the goal, so a feature always needs one test that shows it.
    IReadOnlyList<SuccessCriterion> ProvableCriteria(ExecutionContract contract);

    // Runs each mapped test alone on the run-start code plus the run's new test files (red; when
    // they do not compile there, on the neutralised-behaviour shim, AB#890), 2 or 3 times (random per proof), each run in a
    // fresh scratch environment and every run required to fail an assertion (AB#892); then on the end
    // state (green) and on the end state with coverage (it must execute a changed line, AB#890),
    // and says which criteria that proves. Never throws for what the run did; a run that cannot
    // be proven is recorded as unproven with the reason.
    Task<FeatureProofRecord> ProveAsync(FeatureProofRequest request, CancellationToken ct);
}

// Mapping: the agent's last map_tests, null when it never called it. RunStart: the run's one
// run-start capture (IRunStartBaseline); its test ids say which tests are new. Snapshot: the
// run-start snapshot of the test roots (which files the run added). Criteria: the run's graded
// criteria. OldSuite: the AB#874 old-suite result of that grading. RunTimeout: the cap on each
// test run. Memo: the run's memo of test runs per tree generation. RunStartFiles: the journaled
// run-start hash of every file in the working tree (FileBaseline), null when the run has none;
// the red copy is rebuilt to match it exactly or not at all.
public sealed record FeatureProofRequest(
    ExecutionContract Contract,
    TestMapping Mapping,
    RunStartBaseline RunStart,
    TestEditSnapshot Snapshot,
    IReadOnlyList<CriterionResult> Criteria,
    OldSuiteProof OldSuite,
    TimeSpan RunTimeout,
    FeatureProofMemo Memo,
    IReadOnlyDictionary<string, string> RunStartFiles);

// AB#875: the red and green runs of one run, memoized per tree generation like the canary and
// old-suite runs (TreeMemo): a test graded twice on one tree runs once. AB#890 adds the shim runs
// (keyed "shim <test>") and the coverage runs (Coverage, keyed "coverage <test>"). AB#892: the
// red half's later runs are keyed "red#2 <test>", "red#3 <test>" (or "shim#n <test>").
public sealed class FeatureProofMemo
{
    internal FeatureProofMemo(TreeGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        Runs = new TreeMemo<SingleTestOutcome>(generation);
        Builds = new TreeMemo<string>(generation);
        Coverage = new TreeMemo<CoverageOutcome>(generation);
    }

    internal TreeMemo<SingleTestOutcome> Runs { get; }

    // Why each copy (green, red, shim) did not build ("" when it built).
    internal TreeMemo<string> Builds { get; }

    internal TreeMemo<CoverageOutcome> Coverage { get; }
}
