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

    // AB#883 (ADR-0025 D2): writes to frozen files the run refused and handed back to the agent.
    // Shown on the verdict; it never fails the proof (FrozenFiles does when a frozen file changed).
    public int RefusedEdits { get; init; }

    [JsonIgnore]
    public bool AllProven => Criteria.Count > 0 && Criteria.All(c => c.Proven);
}

// One mapped test. RedDetail: the assertion message, the exception, or why the red half did not
// run. Method: how the red half ran. GreenDetail: why the end-state run did not pass, null when it did.
public sealed record MappedTestProof(
    string TestId,
    string CriterionId,
    RedResult Red,
    string RedDetail,
    ProofMethod Method,
    GreenResult Green,
    string GreenDetail);

// Reason: why the criterion is not proven, in plain words; null when it is.
public sealed record CriterionProof(string CriterionId, bool Proven, string Reason);

// AB#874: the old suite graded by test id on a copy without the run's new test files. Ran and
// Passed count that run's results; Reason is the grader's when it did not hold.
public sealed record OldSuiteProof(bool Held, int Ran, int Passed, string Reason);

// ADR-0025 AD-1: the existing test files and build configuration against the run-start snapshot.
public sealed record FrozenFilesProof(bool Unchanged, string Reason);

// AD-3: only Assertion is red. NotRed: the test passed on the code from before the change.
// ErrorRed: it failed with a crash, a timeout or an exception that is not the framework's
// assertion failure. NotRun: it did not run (not found, not tried). Unavailable: the red half
// could not run at all (the new tests do not build on the code from before the change).
[JsonConverter(typeof(KebabCaseLowerEnumConverter<RedResult>))]
public enum RedResult
{
    Assertion,
    NotRed,
    ErrorRed,
    NotRun,
    Unavailable,
}

[JsonConverter(typeof(KebabCaseLowerEnumConverter<GreenResult>))]
public enum GreenResult
{
    Passed,
    Failed,
    NotRun,
}

// OldCode: the run-start tree plus only the run's new test files. Shim is reserved for the
// neutralised-behaviour shim (AB#890).
[JsonConverter(typeof(KebabCaseLowerEnumConverter<ProofMethod>))]
public enum ProofMethod
{
    OldCode,
    Shim,
}
