using System.Text.Json.Serialization;
using AQueen.Types.Enums;

namespace AQueen.Types.Ledger;

// ADR-0025 D1 (AB#875): the proof of an "Add a feature" run, one control-plane ledger event per
// grading (ControlPlaneLedger.FeatureProof). JournalKind and Step name the journal activity that
// produced it, so a resume replays it instead of appending it again.
// MappingDeclared: the agent called map_tests. MappingProblems: what in its mapping the host
// could not use (an unknown criterion, a name that is not a test's full name). Tests: one entry
// per mapped (criterion, test) pair. Criteria: one entry per criterion that needs proof.
public sealed record FeatureProofRecord
{
    public string JournalKind { get; init; }

    public int Step { get; init; }

    public bool MappingDeclared { get; init; }

    public IReadOnlyList<string> MappingProblems { get; init; } = [];

    public IReadOnlyList<MappedTestProof> Tests { get; init; } = [];

    public IReadOnlyList<CriterionProof> Criteria { get; init; } = [];

    public OldSuiteProof OldSuite { get; init; }

    public FrozenFilesProof FrozenFiles { get; init; }

    // AB#890: how the shim went when the new tests did not compile on the run-start code.
    // ShimBuildFailures counts the shims that did not build (the bench reports the rate).
    public ShimStatus Shim { get; init; }

    public int ShimBuildFailures { get; init; }

    // AB#883 (ADR-0025 D2): writes to frozen files the run refused and handed back to the agent.
    // Shown on the verdict; it never fails the proof (FrozenFiles does when a frozen file changed).
    public int RefusedEdits { get; init; }

    // AB#892: how many times the red half ran each test in this proof (2 or 3, picked at random
    // per proof); 0 when no test ran.
    public int RedRuns { get; init; }

    // AB#914 (FB5): the tests that already failed at run start, kept out of the must-pass set and
    // still run, with how each ended; null when the run kept none.
    public IReadOnlyList<BaselineRedTest> BaselineRed { get; init; }

    [JsonIgnore]
    public bool AllProven => Criteria.Count > 0 && Criteria.All(c => c.Proven);
}

// One mapped test. RedDetail: the assertion message, the exception, or why the red half did not
// run. Method: how the red half ran. GreenDetail: why the end-state run did not pass, null when it did.
// AB#890: CoveredChangedLines: the executable lines inside members the run added or changed that
// the test executed, run alone with coverage on the end state; CoveredLineSamples: a few of
// them as path:line. CoverageDetail: why that does not hold (coverage unavailable, or the test
// does not run the change), null when it does.
// AB#892: the red half runs FeatureProofRecord.RedRuns times, each a process on the same copy,
// and Red is Assertion only when every run failed an assertion; RedAgain and RedAgainDetail are
// the deciding later run: the first that was not assertion-red, else the last (NotRun when the
// first run was not an assertion failure). An assertion failure followed by anything else is
// Unstable.
public sealed record MappedTestProof(
    string TestId,
    string CriterionId,
    RedResult Red,
    string RedDetail,
    ProofMethod Method,
    GreenResult Green,
    string GreenDetail,
    int CoveredChangedLines = 0,
    IReadOnlyList<string> CoveredLineSamples = null,
    string CoverageDetail = null,
    RedResult RedAgain = RedResult.NotRun,
    string RedAgainDetail = null);

// Reason: why the criterion is not proven, in plain words; null when it is.
public sealed record CriterionProof(string CriterionId, bool Proven, string Reason);

// AB#874: the old suite graded by test id on a copy without the run's new test files. Ran and
// Passed count that run's results; Reason is the grader's when it did not hold.
public sealed record OldSuiteProof(bool Held, int Ran, int Passed, string Reason);

// ADR-0025 AD-1: the existing test files and build configuration against the run-start snapshot.
public sealed record FrozenFilesProof(bool Unchanged, string Reason);

// AB#914: a test the run-start run failed, by its listed id, and how it ended in the last grading
// run of the old-suite check.
public sealed record BaselineRedTest(string TestId, BaselineRedEnd End);

// StillRed: it ran and failed. NowGreen: it ran and passed (a bonus, never a failure). Missing: it
// did not run (deleted, renamed, filtered out or skipped). NotRun: the check's run did not happen.
[JsonConverter(typeof(KebabCaseLowerEnumConverter<BaselineRedEnd>))]
public enum BaselineRedEnd
{
    StillRed,
    NowGreen,
    Missing,
    NotRun,
}

// AD-3: only Assertion is red. NotRed: the test passed on the code from before the change.
// ErrorRed: it failed with a crash, a timeout or an exception that is not the framework's
// assertion failure. NotRun: it did not run (not found, not tried). Unavailable: the red half
// could not run at all (the new tests do not build on the code from before the change).
// Unstable (AB#892): the first run failed an assertion and the second, on the same copy, did not
// (the test may depend on state a run leaves behind, or be flaky).
[JsonConverter(typeof(KebabCaseLowerEnumConverter<RedResult>))]
public enum RedResult
{
    Assertion,
    NotRed,
    ErrorRed,
    NotRun,
    Unavailable,
    Unstable,
}

[JsonConverter(typeof(KebabCaseLowerEnumConverter<GreenResult>))]
public enum GreenResult
{
    Passed,
    Failed,
    NotRun,
}

// OldCode: the run-start tree plus only the run's new test files. Shim: the end state with the
// body of every production member the run added or changed neutralised (AB#890), used when the
// new tests do not compile on the run-start tree.
[JsonConverter(typeof(KebabCaseLowerEnumConverter<ProofMethod>))]
public enum ProofMethod
{
    OldCode,
    Shim,
}

// AB#890. NotNeeded: the new tests compiled on the run-start code (or no red half ran). Built:
// the shim built and its tests ran. Unavailable: the shim could not be made (a change it cannot
// neutralise, a file it cannot read back). DidNotBuild: it was made and did not build.
[JsonConverter(typeof(KebabCaseLowerEnumConverter<ShimStatus>))]
public enum ShimStatus
{
    NotNeeded,
    Built,
    Unavailable,
    DidNotBuild,
}
