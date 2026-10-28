using System.Globalization;
using System.Text.Json;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Configurations;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Runtime;

// The run-start baseline over the run's journal. The test run is journaled under IdeAnt's
// step-0 "verify" key in the shape IdeAnt has always written, so an Off run's journal is
// unchanged and a run journaled before this existed replays as it did. The test run is bounded
// by the criterion-run timeout (AB#843) and goes through the single launcher (ADR-0024).
// Stateless: the snapshot lives in the run's journal, never in this object.
public sealed class JournaledRunStartBaseline : IRunStartBaseline
{
    internal const string TestRunKind = "verify";
    internal const string TestIdsKind = "baseline_tests";
    private const int MaxOutputChars = 4000;

    private readonly RunStore _runStore;
    private readonly IProcessLauncher _launcher;
    private readonly IKnownTestsLister _lister;
    private readonly TimeSpan _runTimeout;

    public JournaledRunStartBaseline(RunStore runStore, IProcessLauncher launcher, IKnownTestsLister lister, IOptions<ContractBudgetOptions> budgets)
        : this(runStore, launcher, lister, (budgets?.Value ?? new ContractBudgetOptions()).CriterionRunTimeout)
    {
    }

    internal JournaledRunStartBaseline(RunStore runStore, IProcessLauncher launcher, IKnownTestsLister lister, TimeSpan runTimeout)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(launcher);
        _runStore = runStore;
        _launcher = launcher;
        _lister = lister;
        _runTimeout = runTimeout > TimeSpan.Zero ? runTimeout : CriterionCommands.DefaultRunTimeout;
    }

    // Only the step-0 keys journaled before any work count. Queen does not read them as a
    // sign that the Ant started.
    internal static bool IsBaselineEntry(ActivityJournalEntry entry)
        => entry is not null
            && entry.StepNumber == 0
            && (string.Equals(entry.Kind, TestRunKind, StringComparison.Ordinal) || string.Equals(entry.Kind, TestIdsKind, StringComparison.Ordinal));

    public async Task<RunStartBaseline> CaptureAsync(Ulid runId, string testCommand, string workingDir, bool listTests, CancellationToken ct)
    {
        var journal = await _runStore.ReadJournalAsync(runId, ct).ConfigureAwait(false);

        var run = Journaled<TestRun>(journal, TestRunKind, runId);
        if (run is null)
        {
            var outcome = await _launcher
                .RunAsync(ProcessLaunch.ForCommand(testCommand, workingDir, _runTimeout), ct)
                .ConfigureAwait(false);
            run = new TestRun(outcome.ExitCode, Trim(outcome), outcome.TimedOut ? true : null);
            await AppendAsync(runId, TestRunKind, run, ct).ConfigureAwait(false);
        }

        var tests = Journaled<KnownTestsListing>(journal, TestIdsKind, runId);
        if (tests is null && listTests)
        {
            tests = _lister is null
                ? KnownTestsListing.Unavailable("no test lister")
                : await _lister.ListAsync(testCommand, workingDir, null, ct).ConfigureAwait(false) ?? KnownTestsListing.Unavailable("no listing");
            await AppendAsync(runId, TestIdsKind, tests, ct).ConfigureAwait(false);
        }

        var completed = run.TimedOut != true && run.ExitCode is not null;
        var listed = tests is { Listed: true, Tests.Count: > 0 };
        return new RunStartBaseline
        {
            Captured = completed,
            TestCommand = testCommand,
            ExitCode = run.ExitCode,
            Output = run.TrimmedOutput,
            TestsListed = listed,
            TestIds = listed ? tests.Tests : [],
            Failure = completed
                ? null
                : run.TimedOut == true
                    ? $"the run-start test run timed out after {_runTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s"
                    : "the run-start test run recorded no exit code",
        };
    }

    private static T Journaled<T>(IReadOnlyList<ActivityJournalEntry> journal, string kind, Ulid runId)
        where T : class
    {
        var entry = journal.LastOrDefault(e => e.StepNumber == 0 && string.Equals(e.Kind, kind, StringComparison.Ordinal));
        return entry is null
            ? null
            : JsonSerializer.Deserialize<T>(entry.ResultJson, AQueenJson.Options)
                ?? throw new InvalidOperationException($"journal entry for (step 0, kind '{kind}') of run {runId} deserialized to null.");
    }

    private Task AppendAsync<T>(Ulid runId, string kind, T value, CancellationToken ct)
        => _runStore.AppendActivityAsync(
            new ActivityJournalEntry(runId, 0, kind, JsonSerializer.Serialize(value, AQueenJson.Options), DateTimeOffset.UtcNow),
            ct);

    private static string Trim(ProcessOutcome outcome)
    {
        var combined = outcome.Stdout + outcome.Stderr;
        return combined.Length <= MaxOutputChars ? combined : combined[..MaxOutputChars] + "\n...(truncated)";
    }

    // IdeAnt's step-0 VerifyResult shape. TimedOut is written only when true, so an Off run's
    // journal entry is byte-identical to what IdeAnt wrote before this seam existed.
    internal sealed record TestRun(int? ExitCode, string TrimmedOutput, bool? TimedOut);
}
