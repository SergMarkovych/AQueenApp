using AQueen.Types.Contracts;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Runtime;

// ADR-0022 trigger 1, Phase 5 precondition (AB#766): the run's test command, run once before
// any work, plus the test ids the working dir listed then. One snapshot per run, journaled at
// step 0, so the Live compile and IdeAnt's initial verify read the same run.
// Captured is false (with Failure) when the test run did not finish. ExitCode then still holds
// what the launcher reported (-1 on a timeout), for IdeAnt's observation, but the snapshot
// never reads as green or red: ToTestBaseline is NotCaptured.
public sealed record RunStartBaseline
{
    public bool Captured { get; init; }

    public string TestCommand { get; init; }

    public int? ExitCode { get; init; }

    // The trimmed test output: IdeAnt's first observation.
    public string Output { get; init; }

    // False when nobody listed the tests, or the listing failed or named none. TestIds is then empty.
    public bool TestsListed { get; init; }

    public IReadOnlyList<string> TestIds { get; init; } = [];

    public string Failure { get; init; }

    public static RunStartBaseline Unavailable(string testCommand, string failure)
        => new() { TestCommand = testCommand, Failure = failure };

    public TestBaseline ToTestBaseline()
        => Captured && ExitCode is { } exitCode && !string.IsNullOrWhiteSpace(TestCommand)
            ? TestBaseline.FromExitCodes(new Dictionary<string, int>(StringComparer.Ordinal) { [TestCommand] = exitCode })
            : TestBaseline.NotCaptured;
}

public interface IRunStartBaseline
{
    // Replay-or-capture. The first call for a run launches testCommand once and journals the
    // result at step 0; every later call for that run (IdeAnt after a Live compile, or a resumed
    // run) replays it and never runs the tests again. listTests also lists the test ids the
    // same way; without it nothing is listed and ids journaled by an earlier call are returned.
    // A launch that cannot start throws, and nothing is journaled.
    Task<RunStartBaseline> CaptureAsync(Ulid runId, string testCommand, string workingDir, bool listTests, CancellationToken ct);
}
