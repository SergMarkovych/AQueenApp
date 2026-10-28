using AQueen.Types.Contracts;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Runtime;

// ADR-0022 trigger 1, Phase 5 precondition (AB#766), unified with the AB#861 tests-pass
// baseline: the run's one run-start test run (with the host TRX logger) and listing, journaled
// at step 0. The Live compile's trigger 1, IdeAnt's step-0 observation and the RequireBaselineTests
// grading (Suite) all read it.
// Captured is the trigger-1 reading only: false (with Failure) unless the run finished, the
// listing named tests, the TRX was readable and complete, and a non-zero exit came with at least
// one Failed result. ExitCode and Output are what the launcher reported either way (IdeAnt
// observes them) and Suite keeps AB#861's own fallbacks.
public sealed record RunStartBaseline
{
    public bool Captured { get; init; }

    // 0: before the first compile round (or the Ant); n: after the n-th answered clarify round.
    public int Point { get; init; }

    public string TestCommand { get; init; }

    public int? ExitCode { get; init; }

    // The trimmed test output: IdeAnt's first observation.
    public string Output { get; init; }

    // False when nothing was listed, or the listing failed or named none. TestIds is then empty.
    public bool TestsListed { get; init; }

    public IReadOnlyList<string> TestIds { get; init; } = [];

    // The listing ran and named no test: the working dir has no tests yet. Captured is then
    // false (zero tests run is no evidence), but a new test cannot pass before it exists.
    public bool NoTestsAtStart { get; init; }

    // The run-start TRX outcomes of the test command's run; null when no TRX was read.
    public IReadOnlyList<string> PassedTests { get; init; }

    public IReadOnlyList<string> FailedTests { get; init; }

    public string Failure { get; init; }

    // The AB#861 run-start suite of every captured command.
    internal TestSuiteBaseline Suite { get; init; } = TestSuiteBaseline.None;

    public static RunStartBaseline Unavailable(string testCommand, string failure)
        => new() { TestCommand = testCommand, Failure = failure };

    public TestBaseline ToTestBaseline()
        => Captured && ExitCode is { } exitCode && !string.IsNullOrWhiteSpace(TestCommand)
            ? TestBaseline.FromRun(new Dictionary<string, int>(StringComparer.Ordinal) { [TestCommand] = exitCode }, PassedTests, FailedTests)
            : TestBaseline.NotCaptured;
}

public interface IRunStartBaseline
{
    // Replay-or-capture. point: the capture point the caller needs (the Live compile passes its
    // clarify round), replayed when journaled, else captured once and journaled; null: the latest
    // capture of the run, else point 0 (IdeAnt, which also reads a step-0 "verify" a run journaled
    // before AB#766). Each capture runs the test command once, plus each other run_tests command
    // when listTests; listTests also lists the tests. A launch that cannot start throws, and
    // nothing is journaled.
    Task<RunStartBaseline> CaptureAsync(
        Ulid runId,
        string testCommand,
        IReadOnlyList<string> runTestsCommands,
        string workingDir,
        int? point,
        bool listTests,
        CancellationToken ct);
}
