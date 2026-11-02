using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Runtime;

// The run-start capture over the run's journal: step 0, kind "test-suite-baseline", one entry
// per capture point. A run journaled before AB#766 is read too: its step-0 "verify" entry gives
// the exit code and output, and its suite is unrecorded (the tree may already be edited).
// Launches go through IProcessLauncher (ADR-0024), bounded by the criterion-run timeout (AB#843).
// Stateless: every snapshot lives in the run's journal.
public sealed class JournaledRunStartBaseline : IRunStartBaseline
{
    internal const string CaptureKind = "test-suite-baseline";
    internal const string LegacyTestRunKind = "verify";
    private const string FileBaselineKind = "baseline";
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
        ArgumentNullException.ThrowIfNull(lister);
        _runStore = runStore;
        _launcher = launcher;
        _lister = lister;
        _runTimeout = runTimeout > TimeSpan.Zero ? runTimeout : CriterionCommands.DefaultRunTimeout;
    }

    // The step-0 entries written before any work. Queen does not read them as a sign the Ant started.
    internal static bool IsBaselineEntry(ActivityJournalEntry entry)
        => entry is not null
            && entry.StepNumber == 0
            && (string.Equals(entry.Kind, CaptureKind, StringComparison.Ordinal) || string.Equals(entry.Kind, LegacyTestRunKind, StringComparison.Ordinal));

    // A run-start capture entry (step 0, one per capture point), journaled under its point's key.
    internal static bool IsCaptureEntry(ActivityJournalEntry entry)
        => entry is not null && entry.StepNumber == 0 && string.Equals(entry.Kind, CaptureKind, StringComparison.Ordinal);

    // AB#863: the project shapes of the run's latest run-start capture (the one CaptureAsync
    // replays for point null), null when the journal holds no capture or it recorded none.
    internal static IReadOnlyList<ProjectShape> RunStartProjectsOf(IReadOnlyList<ActivityJournalEntry> journal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        var latest = journal.LastOrDefault(IsCaptureEntry);
        return latest is null ? null : JsonSerializer.Deserialize<RunStartCapture>(latest.ResultJson, AQueenJson.Options)?.Projects;
    }

    // AB#849: (kind, key) is unique in a signed journal; a capture is unique per point.
    internal static string CaptureKey(int point) => "point-" + point.ToString(CultureInfo.InvariantCulture);

    public async Task<RunStartBaseline> CaptureAsync(
        Ulid runId,
        string testCommand,
        IReadOnlyList<string> runTestsCommands,
        string workingDir,
        int? point,
        bool listTests,
        CancellationToken ct)
    {
        var journal = await _runStore.ReadJournalAsync(runId, ct).ConfigureAwait(false);
        var captures = journal
            .Where(e => e.StepNumber == 0 && string.Equals(e.Kind, CaptureKind, StringComparison.Ordinal))
            .Select(e => Deserialize<RunStartCapture>(e, runId))
            .ToList();
        var legacy = journal.LastOrDefault(e => e.StepNumber == 0 && string.Equals(e.Kind, LegacyTestRunKind, StringComparison.Ordinal)) is { } verify
            ? Deserialize<LegacyTestRun>(verify, runId)
            : null;

        RunStartCapture chosen;
        if (point is { } wanted)
        {
            chosen = captures.LastOrDefault(c => (c.Point ?? 0) == wanted);
        }
        else
        {
            chosen = captures.LastOrDefault();
            if (chosen is null && legacy is not null)
            {
                return View(Unrecorded(testCommand, runTestsCommands, "the run was resumed without a run-start listing"), legacy);
            }
        }

        if (chosen is not null && (chosen.ExitCode is not null || chosen.TimedOut is not null || legacy is not null))
        {
            return View(chosen, legacy);
        }

        // An AB#861 entry with no test run of its own and no legacy run beside it: run the test
        // command now and keep that entry's suite. A journal with the step-0 file baseline but no
        // capture belongs to a run resumed on an edited tree, so nothing is listed then.
        // AB#849: never a fresh run-start capture once the run has started.
        await _runStore.ThrowIfRunStartedAsync(runId, CaptureKind, ct).ConfigureAwait(false);
        var unrecorded = chosen is null && journal.Any(e => e.StepNumber == 0 && string.Equals(e.Kind, FileBaselineKind, StringComparison.Ordinal));
        var capture = await CaptureOnceAsync(
            _lister, _launcher, testCommand, runTestsCommands, workingDir,
            listTests: listTests && chosen is null && !unrecorded,
            unrecorded: unrecorded,
            point ?? 0,
            _runTimeout,
            ct).ConfigureAwait(false);
        if (chosen is not null)
        {
            capture = capture with { Listings = chosen.Listings, Projects = chosen.Projects };
        }

        await _runStore
            .AppendActivityAsync(
                new ActivityJournalEntry(runId, 0, CaptureKind, JsonSerializer.Serialize(capture, AQueenJson.Options), DateTimeOffset.UtcNow),
                CaptureKey(capture.Point ?? 0),
                ct)
            .ConfigureAwait(false);
        return View(capture, null);
    }

    // One capture: the project shapes, then per command (the test command, and each other
    // run_tests command when listTests) the listing and one TRX run. The test command runs
    // once whatever happens: plainly when it is not a run_tests command (or the TRX run could
    // not launch), so its exit code and output are always known.
    internal static async Task<RunStartCapture> CaptureOnceAsync(
        IKnownTestsLister lister,
        IProcessLauncher launcher,
        string testCommand,
        IReadOnlyList<string> runTestsCommands,
        string workingDir,
        bool listTests,
        bool unrecorded,
        int point,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lister);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(testCommand);
        var bound = (runTestsCommands ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        var test = TestBaseline.NormalizeCommand(testCommand);
        var commands = new[] { test }
            .Concat(listTests ? bound.Select(TestBaseline.NormalizeCommand) : [])
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var projects = unrecorded ? [] : ProjectShapes.Capture(workingDir);
        var listings = new List<CommandListing>(commands.Count);
        ProcessOutcome testOutcome = null;
        foreach (var command in commands)
        {
            var isTest = string.Equals(command, test, StringComparison.Ordinal);
            if (!TriviallyTrueCriteria.WithinRunTestsBound(new ExitCodeCheck(command, 0), bound))
            {
                if (isTest)
                {
                    testOutcome = await launcher.RunAsync(ProcessLaunch.ForCommand(testCommand, workingDir, timeout), ct).ConfigureAwait(false);
                }
                continue;
            }

            var listing = unrecorded
                ? KnownTestsListing.Unavailable("the run was resumed without a run-start listing")
                : listTests
                    ? await lister.ListAsync(command, workingDir, timeout, ct).ConfigureAwait(false) ?? KnownTestsListing.Unavailable("no listing")
                    : KnownTestsListing.Unavailable("not listed");
            var (run, outcome) = await CriterionCommands.RunCapturingAsync(launcher, command, workingDir, timeout, ct).ConfigureAwait(false);
            if (isTest)
            {
                testOutcome = outcome ?? await launcher.RunAsync(ProcessLaunch.ForCommand(testCommand, workingDir, timeout), ct).ConfigureAwait(false);
            }
            listings.Add(new CommandListing(command, listing, unrecorded || outcome is null ? null : run));
        }

        return new RunStartCapture(
            listings,
            projects,
            point,
            test,
            testOutcome.ExitCode,
            testOutcome.TimedOut ? true : null,
            Trim(testOutcome));
    }

    // AB#861's reading of a run journaled before any capture existed.
    private static RunStartCapture Unrecorded(string testCommand, IReadOnlyList<string> runTestsCommands, string reason)
        => new(
            [.. new[] { testCommand }.Concat(runTestsCommands ?? [])
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(TestBaseline.NormalizeCommand)
                .Distinct(StringComparer.Ordinal)
                .Select(c => new CommandListing(c, KnownTestsListing.Unavailable(reason)))],
            [],
            0,
            string.IsNullOrWhiteSpace(testCommand) ? testCommand : TestBaseline.NormalizeCommand(testCommand));

    internal static RunStartBaseline View(RunStartCapture capture, LegacyTestRun legacy)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var testCommand = capture.TestCommand;
        var exitCode = capture.ExitCode ?? legacy?.ExitCode;
        var timedOut = (capture.TimedOut ?? legacy?.TimedOut) == true;
        var suite = capture.Suite;
        var listing = string.IsNullOrWhiteSpace(testCommand) ? KnownTestsListing.Unavailable("no test command") : suite.ListingFor(testCommand);
        var startRun = string.IsNullOrWhiteSpace(testCommand) ? null : suite.StartRunFor(testCommand);
        var listed = listing is { Listed: true, Tests.Count: > 0 };
        var trxRead = startRun is { RanTests: not null };
        return new RunStartBaseline
        {
            Captured = Unproven(exitCode, timedOut, listing, startRun) is null,
            Failure = Unproven(exitCode, timedOut, listing, startRun),
            Point = capture.Point ?? 0,
            TestCommand = testCommand,
            ExitCode = exitCode,
            Output = capture.Output ?? legacy?.TrimmedOutput,
            TestsListed = listed,
            TestIds = listed ? listing.Tests : [],
            // An empty listing counts only when the start run also ran no test: project discovery
            // cannot see every test project (an .fsproj, xunit from Directory.Build.props).
            NoTestsAtStart = listing is { Listed: true, Tests.Count: 0 } && startRun?.TestsRan is not > 0,
            PassedTests = trxRead ? startRun.PassedTests ?? [] : null,
            FailedTests = trxRead ? startRun.FailedTests ?? [] : null,
            Suite = suite,
        };
    }

    // Why the capture cannot be read as green or red for trigger 1, null when it can. A red
    // reading needs a Failed result: a non-zero exit with no TRX, or none failed (a restore or
    // build error, a locked file, MSB1003), says nothing about the tests.
    private static string Unproven(int? exitCode, bool timedOut, KnownTestsListing listing, CriterionRun startRun)
    {
        if (timedOut)
        {
            return "the run-start test run timed out";
        }
        if (exitCode is not { } code)
        {
            return "the run-start test run recorded no exit code";
        }
        if (listing is { Listed: true, Tests.Count: 0 })
        {
            return "the run-start listing named no test (the working dir has none yet)";
        }
        if (listing is not { Listed: true })
        {
            return $"the run-start listing failed ({listing?.Failure ?? "none"})";
        }
        if (startRun is not { RanTests: not null })
        {
            return "the run-start test run wrote no readable TRX";
        }
        if (startRun.RunAborted)
        {
            return "the run-start test run did not complete";
        }
        return code != 0 && (startRun.FailedTests?.Count ?? 0) == 0
            ? $"the run-start test run exited {code.ToString(CultureInfo.InvariantCulture)} with no failed test"
            : null;
    }

    private static T Deserialize<T>(ActivityJournalEntry entry, Ulid runId)
        where T : class
        => JsonSerializer.Deserialize<T>(entry.ResultJson, AQueenJson.Options)
            ?? throw new InvalidOperationException($"journal entry for (step 0, kind '{entry.Kind}') of run {runId} deserialized to null.");

    private static string Trim(ProcessOutcome outcome)
    {
        var combined = outcome.Stdout + outcome.Stderr;
        return combined.Length <= MaxOutputChars ? combined : combined[..MaxOutputChars] + "\n...(truncated)";
    }

    // The step-0 "verify" entry IdeAnt wrote before AB#766.
    internal sealed record LegacyTestRun(int? ExitCode, string TrimmedOutput, bool? TimedOut);
}

// The journaled capture. Listings and Projects are the AB#861 TestSuiteBaseline shape, so an
// entry AB#861 journaled reads as one with no test run of its own (ExitCode null).
internal sealed record RunStartCapture(
    IReadOnlyList<CommandListing> Listings,
    IReadOnlyList<ProjectShape> Projects,
    int? Point = null,
    string TestCommand = null,
    int? ExitCode = null,
    bool? TimedOut = null,
    string Output = null)
{
    [JsonIgnore]
    public TestSuiteBaseline Suite => new(Listings ?? [], Projects ?? []);
}
