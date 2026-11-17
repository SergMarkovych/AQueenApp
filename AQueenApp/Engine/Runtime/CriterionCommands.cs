using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Runtime;

// AB#843: what one criterion command did. TestsPassed: the run's TRX shows a passed test,
// and, for a filter on test names, a passed test the filter names. Failure: why the run
// cannot pass (timed out, no TRX, refused), null otherwise.
// AB#861: TestsRan counts the TRX results; RanTests and PassedTests name them (TRX test name
// and Class.Method), and NotExecutedTests the skipped ones (outcome NotExecuted). RunAborted: a
// TRX ResultSummary says the run did not complete (Aborted, Error, Timeout). A journal
// entry from before AB#861 replays them as 0 and null. AB#766: FailedTests names the results
// with outcome Failed (null before AB#766), so a red run-start suite is told from a build error.
// AB#891: HookViolation (an add-only run's old-suite run with the assembly check): why the copy's
// build holds test setup code outside the test roots that was not there at run start; null when
// it holds none or was not checked.
// AB#914: CountersAgree: every TRX's ResultSummary Counters match the results read from it
// (TrxResults); false when not checked (no TRX, or a journal entry from before AB#914).
// FailedResults: the names of each Failed result (test name and Class.Method), one entry per
// result, duplicates kept; null when not read (no TRX, or a journal entry from before it existed).
internal sealed record CriterionRun(
    int ExitCode,
    bool TestsPassed,
    string Failure,
    int TestsRan = 0,
    IReadOnlyList<string> RanTests = null,
    IReadOnlyList<string> PassedTests = null,
    IReadOnlyList<string> NotExecutedTests = null,
    bool RunAborted = false,
    IReadOnlyList<string> FailedTests = null,
    string HookViolation = null,
    bool CountersAgree = false,
    IReadOnlyList<IReadOnlyList<string>> FailedResults = null);

// What a run's TRX files hold. Results counts UnitTestResult elements; Ran, Passed and
// NotExecuted hold each result's test name and the Class.Method of its test definition. Aborted:
// some TRX's ResultSummary outcome is Aborted, Error or Timeout (e.g. the testhost crashed).
// AB#914: CountersAgree: in every TRX, ResultSummary/Counters has total equal to its results,
// passed and failed equal to its Passed and Failed results, and executed between those. A
// data-driven parent result (its rows in InnerResults) is left out of those counts, as the TRX
// logger leaves it out. FailedResults: each Failed result's names, data-driven parents left out.
internal sealed record TrxResults(int Results, IReadOnlySet<string> Ran, IReadOnlySet<string> Passed, IReadOnlySet<string> NotExecuted, bool Aborted, IReadOnlySet<string> Failed = null, bool CountersAgree = false, IReadOnlyList<IReadOnlyList<string>> FailedResults = null);

// AB#843: grades the ExitCodeCheck criteria of one working-tree state by running each
// criterion's own command, never by another command's exit code.
//   - The loop already ran the contract's test command for this state, so a criterion on
//     the plain test command is graded from that exit code (unknown fails), as before.
//     Plain means the contract's test command or a run_tests bound command itself, with
//     nothing added (in a planned contract both are `dotnet test`).
//   - Any other command must pass the compiler's run_tests allowlist
//     (TriviallyTrueCriteria.WithinRunTestsBound); outside it the criterion fails and
//     nothing is started.
//   - A run passes on its exit code AND the TRX the host asked VSTest to write into a
//     host-owned directory outside the working dir: stdout is the repo's to forge, and
//     VSTest exits 0 when a filter matches nothing. AB#914: a RequireBaselineTests run that
//     keeps tests red may exit non-zero on the TRX alone (BaselineShortfall), so there the
//     TRX's own counters must also match its results (CountersAgree).
//   - Each distinct command (whitespace-normalized) runs once per tree generation, one at a
//     time: runs in one working tree share bin/obj. AB#881: the generation (TreeGeneration)
//     advances on every action that may change the tree, run_tests included, so a result
//     recorded before it is never reused after it.
// AB#861: a RequireBaselineTests check also needs the run-start suite (TestSuiteBaseline). No
// project file may have changed what the build leaves out; a plain command still needs the
// loop's exit code, and then its own TRX run too (VSTest exits 0 when no test is available);
// in that run at least one test ran, and every test the command listed at run start ran and
// passed. When the run-start listing failed, at least one passed test is required instead.
// AB#868: then the assertion canary (AssertionCanary) must hold on a copy of the tree: a
// shadowed Assert or a runner that reports no failure fails the check.
// AB#914 (ADR-0025 FB5): on a run that is not "Fix a bug" (KeepsBaselineRed), the listed tests the
// run-start run failed (BaselineRedOf) leave the must-pass set but must still run, and a non-zero
// exit holds only when every failed test also failed at run start.
// One instance per loop exit code; not thread-safe.
internal sealed class CriterionCommands
{
    private const string TrxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    private const int MaxNamedTests = 10;

    private const string NoTestPassed = "no test passed";

    private const string NoPassedTestMatches = "no passed test matches the filter";

    private static readonly XmlReaderSettings TrxReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    private readonly HashSet<string> _plainTestCommands;
    private readonly string _testCommand;
    private readonly int? _testExitCode;
    private readonly IReadOnlyList<string> _runTestsCommands;
    private readonly Func<string, CancellationToken, Task<CriterionRun>> _run;
    private readonly string _workingDir;
    private readonly TestSuiteBaseline _suite;
    private readonly TreeMemo<CriterionRun> _runs;
    private readonly TreeMemo<string> _failures;
    private readonly Dictionary<(bool Strict, int Generation), IReadOnlyList<string>> _projectViolations = [];
    private readonly Func<string, CancellationToken, Task<CanaryVerdict>> _canary;
    private readonly TreeMemo<CanaryVerdict> _canaries;
    private readonly TreeGeneration _generation;
    private readonly int _testExitCodeGeneration;
    private readonly Func<string, CancellationToken, Task<CriterionRun>> _oldSuite;
    private readonly TreeMemo<CriterionRun> _oldSuiteRuns;
    private readonly bool _keepsBaselineRed;

    private static readonly IReadOnlySet<string> NoBaselineRed = new HashSet<string>(StringComparer.Ordinal);

    private CriterionCommands(
        string testCommand,
        int? testExitCode,
        IReadOnlyList<string> runTestsCommands,
        Func<string, CancellationToken, Task<CriterionRun>> run,
        string workingDir,
        TestSuiteBaseline suite,
        Func<string, CancellationToken, Task<CanaryVerdict>> canary,
        TreeGeneration generation,
        int testExitCodeGeneration,
        Func<string, CancellationToken, Task<CriterionRun>> oldSuite,
        bool keepsBaselineRed)
    {
        _plainTestCommands = runTestsCommands
            .Append(testCommand)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(TestBaseline.NormalizeCommand)
            .ToHashSet(StringComparer.Ordinal);
        _testCommand = testCommand;
        _testExitCode = testExitCode;
        _runTestsCommands = runTestsCommands;
        _run = run;
        _workingDir = workingDir;
        _suite = suite ?? TestSuiteBaseline.None;
        _canary = canary;
        _generation = generation;
        _runs = new TreeMemo<CriterionRun>(generation);
        _failures = new TreeMemo<string>(generation);
        _canaries = new TreeMemo<CanaryVerdict>(generation);
        _testExitCodeGeneration = testExitCodeGeneration;
        _oldSuite = oldSuite;
        _oldSuiteRuns = new TreeMemo<CriterionRun>(generation);
        _keepsBaselineRed = keepsBaselineRed;
    }

    public static TimeSpan DefaultRunTimeout { get; } = new ContractBudgetOptions().CriterionRunTimeout;

    // testExitCode: the exit code of the loop's own run of the contract's test command in
    // this tree state, null when unknown. run: how a criterion command is executed; by
    // default RunAsync in the contract's working dir, bounded by DefaultRunTimeout.
    // suite: the run-start suite for RequireBaselineTests checks; null grades them as if
    // the listing had failed and with no project file to compare. canary: how the AB#868
    // assertion canary runs for a RequireBaselineTests command; by default AssertionCanary.RunAsync
    // over the contract's working dir, bounded by DefaultRunTimeout. generation: the run's tree
    // generation (AB#881); results are memoized per generation. Null: one fixed generation.
    // testExitCodeGeneration: the generation testExitCode was recorded at, null for the current
    // one. On a later generation the exit code is unknown, so a plain command fails. oldSuite
    // (AB#874): how a RequireBaselineTests command runs on a copy without the test files an
    // add-only run added (RunWithoutAddedTestsAsync); used only for an add-only contract, where
    // null fails closed because the run-start snapshot is the caller's. kind (AB#914): the run's
    // sealed task kind; "Fix a bug" (the default) keeps every run-start red test required.
    public static CriterionCommands For(
        ExecutionContract contract,
        int? testExitCode,
        Func<string, CancellationToken, Task<CriterionRun>> run = null,
        TestSuiteBaseline suite = null,
        Func<string, CancellationToken, Task<CanaryVerdict>> canary = null,
        TreeGeneration generation = null,
        int? testExitCodeGeneration = null,
        Func<string, CancellationToken, Task<CriterionRun>> oldSuite = null,
        TaskKind kind = TaskKind.FixBug)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var workingDir = contract.Environment.WorkingDir;
        generation ??= new TreeGeneration();
        if (TestEditRules.RootsOf(contract) is null)
        {
            oldSuite = null;
        }
        else
        {
            oldSuite ??= (_, _) => Task.FromResult(new CriterionRun(-1, false, NoSnapshot));
        }
        return new CriterionCommands(
            contract.Environment.TestCommand,
            testExitCode,
            TriviallyTrueCriteria.RunTestsCommands(contract),
            run ?? ((command, ct) => RunAsync(ProcessLauncher.Shared, command, workingDir, DefaultRunTimeout, ct)),
            workingDir,
            suite,
            canary ?? ((command, ct) => AssertionCanary.RunAsync(ProcessLauncher.Shared, command, workingDir, AssertionCanary.TrustedGlob(contract), DefaultRunTimeout, ct)),
            generation,
            testExitCodeGeneration ?? generation.Value,
            oldSuite,
            KeepsBaselineRed(kind));
    }

    // AB#914 (ADR-0025 FB5): every kind but "Fix a bug" keeps the tests that already failed at run
    // start out of the must-pass set; a fix must make them pass.
    internal static bool KeepsBaselineRed(TaskKind kind) => kind != TaskKind.FixBug;

    private const string NoSnapshot = "the run-start snapshot of the tests is not available, so the files the run added cannot be told apart";

    // AB#874 (ADR-0025 AD-1): command run on a host copy of workingDir without the files the run
    // added under the test roots (present now, absent from the run-start snapshot, compared
    // case-insensitively), so a new file cannot change what the old tests prove (an assembly
    // initializer, a module initializer or a test framework attribute). The copy has no build
    // output, so --no-build / --no-restore are dropped. A copy that cannot be made fails closed.
    public static Task<CriterionRun> RunWithoutAddedTestsAsync(
        IProcessLauncher launcher,
        string command,
        string workingDir,
        string testRoots,
        TestEditSnapshot snapshot,
        TimeSpan timeout,
        CancellationToken ct)
        => RunWithoutAddedTestsAsync(launcher, command, workingDir, testRoots, snapshot, null, timeout, ct);

    // AB#891: hooks (the run's assembly check, null for none) reads the copy's build once the run
    // is done; what it finds is the run's HookViolation.
    public static async Task<CriterionRun> RunWithoutAddedTestsAsync(
        IProcessLauncher launcher,
        string command,
        string workingDir,
        string testRoots,
        TestEditSnapshot snapshot,
        AssemblyHookGate hooks,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(testRoots);
        if (snapshot is null)
        {
            return new CriterionRun(-1, false, NoSnapshot);
        }

        using var copy = HostTreeCopy.Create(
            workingDir,
            "aqueen-old-suite-",
            path => TestEditRules.IsUnderRoots(testRoots, path) && !snapshot.Contains(path),
            out var failure);
        if (copy is null)
        {
            return new CriterionRun(-1, false, "the tree without the run's new test files could not be copied: " + failure);
        }

        // AB#894: the edited files that had test hooks by syntax at run start, which only this
        // run's assembly check can vouch for.
        var hookedEdits = snapshot.HookedEdits(workingDir);
        if (hooks is null)
        {
            var plain = await RunAsync(launcher, AssertionCanary.WithoutBuildSwitches(command), copy.Tree, timeout, ct).ConfigureAwait(false);
            return hookedEdits.Count == 0 ? plain : plain with { HookViolation = TestEditRules.UncheckedHookedEdit(hookedEdits[0]) };
        }

        // AB#891: build and read the copy before any of its code runs, then run it unbuilt, and
        // check that the assemblies it ran are the ones read.
        var reading = await hooks.BuildAndReadAsync(command, copy.Tree, null, timeout, ct).ConfigureAwait(false);
        var (run, outcome) = await RunCapturingAsync(launcher, AssertionCanary.WithoutBuildSwitches(command) + " --no-build", copy.Tree, timeout, ct).ConfigureAwait(false);
        return run with { HookViolation = reading.Violation(hookedEdits) ?? reading.Ran(outcome?.Stdout) };
    }

    public async Task<bool> PassesAsync(ExitCodeCheck check, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (string.IsNullOrWhiteSpace(check.Command))
        {
            return false;
        }

        var command = TestBaseline.NormalizeCommand(check.Command);
        var plain = _plainTestCommands.Contains(command);
        if (plain && !check.RequireBaselineTests)
        {
            var exitCode = TestExitCode();
            return exitCode.HasValue && exitCode.Value == check.Expected;
        }

        if (!plain && !TriviallyTrueCriteria.WithinRunTestsBound(check, _runTestsCommands))
        {
            return false;
        }

        // AB#914: with tests kept red, the TRX run below says whether only they failed.
        var baselineRed = check.RequireBaselineTests ? BaselineRedFor(command) : NoBaselineRed;
        if (check.RequireBaselineTests && plain)
        {
            var testExitCode = TestExitCode();
            if (testExitCode != check.Expected && (testExitCode is null || baselineRed.Count == 0))
            {
                return Fail(command, $"the test command exited {testExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, expected {check.Expected}");
            }
        }

        var run = await _runs.GetOrRunAsync(command, t => _run(check.Command.Trim(), t), ct).ConfigureAwait(false);

        if (!check.RequireBaselineTests)
        {
            return run.Failure is null && run.TestsPassed && run.ExitCode == check.Expected;
        }

        var listing = _suite.ListingFor(command);
        if (BaselineShortfall(run, check.Expected, listing, _suite.StartRunFor(command), baselineRed) is { } shortfall)
        {
            return Fail(command, shortfall);
        }

        // An empty listing (no test at run start) keeps the unavailable-listing fallback.
        if (ProjectViolations(strict: listing is not { Listed: true, Tests.Count: > 0 }) is { Count: > 0 } violations)
        {
            return Fail(command, "a project file changed which tests are built or run: " + string.Join("; ", violations));
        }

        // AB#868: last, as it builds a copy of the tree: the tests' Assert must still fail.
        var canary = await _canaries.GetOrRunAsync(command, t => _canary(check.Command.Trim(), t), ct).ConfigureAwait(false);

        if (canary.Outcome == CanaryOutcome.NotHeld)
        {
            return Fail(command, canary.Reason);
        }

        // AB#874: an add-only run's new test files must not change what the old tests prove, so
        // the old suite is graded again, by test id, on a copy without them.
        if (_oldSuite is null)
        {
            return true;
        }
        // Per tree generation (AB#881): an edit after this grading makes the next one run again.
        var oldRun = await _oldSuiteRuns.GetOrRunAsync(command, t => _oldSuite(check.Command.Trim(), t), ct).ConfigureAwait(false);

        // AB#891: that build holds no test setup code outside the test roots it did not have at
        // run start (first: a copy that could not be read also runs no test).
        if (oldRun.HookViolation is { } hook)
        {
            return Fail(command, hook);
        }

        return BaselineShortfall(oldRun, check.Expected, listing, _suite.StartRunFor(command), baselineRed) is not { } oldShortfall
            || Fail(command, "with the test files this run added taken out, the old tests do not hold: " + oldShortfall);
    }

    // AB#868: the assertion canary of this check's command in the current tree generation, null
    // when it did not run (the check failed earlier or has no RequireBaselineTests). Its Notes
    // are for the reviewer.
    public CanaryVerdict CanaryOf(ExitCodeCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return string.IsNullOrWhiteSpace(check.Command)
            ? null
            : _canaries[check.Command];
    }

    // AB#894: why the run's assembly check does not vouch for the current tree generation, null
    // when it read the build and found no test hook changed since run start. The check is the
    // old-suite run of the contract's test command, shared with that command's tests-pass
    // grading. No old-suite run, or one that did not complete, vouches for nothing.
    public async Task<string> AssemblyHookFailureAsync(CancellationToken ct)
    {
        if (_oldSuite is null || string.IsNullOrWhiteSpace(_testCommand))
        {
            return "no assembly check ran";
        }

        var run = await _oldSuiteRuns.GetOrRunAsync(TestBaseline.NormalizeCommand(_testCommand), t => _oldSuite(_testCommand.Trim(), t), ct).ConfigureAwait(false);
        return run.HookViolation ?? run.Failure;
    }

    // AB#875: the AB#874 old-suite run of this check's command in the current tree generation,
    // null when it did not run (no add-only contract, or the check failed before it).
    public CriterionRun OldSuiteOf(ExitCodeCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return string.IsNullOrWhiteSpace(check.Command) || _oldSuite is null
            ? null
            : _oldSuiteRuns[check.Command];
    }

    // AB#909: the run of this check's command in the current tree generation, null when it did not
    // run (a plain command graded on the loop's exit code, one outside the run_tests bound).
    public CriterionRun RunOf(ExitCodeCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return string.IsNullOrWhiteSpace(check.Command)
            ? null
            : _runs[check.Command];
    }

    // AB#914: the tests this command keeps red (BaselineRedOf), in order; empty on a "Fix a bug" run.
    public IReadOnlyList<string> BaselineRedIds(string command)
        => string.IsNullOrWhiteSpace(command) ? [] : [.. BaselineRedFor(TestBaseline.NormalizeCommand(command)).Order(StringComparer.Ordinal)];

    // AB#914: each test this check's command keeps red and how it ended in the command's run in the
    // current tree generation; empty when it keeps none.
    public IReadOnlyList<BaselineRedTest> BaselineRedOf(ExitCodeCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (!check.RequireBaselineTests || string.IsNullOrWhiteSpace(check.Command))
        {
            return [];
        }

        var run = _runs[check.Command];
        return [.. BaselineRedIds(check.Command).Select(t => new BaselineRedTest(t, EndOf(t, run)))];
    }

    // AB#914: how a test kept red ended in run, by its exact id.
    internal static BaselineRedEnd EndOf(string test, CriterionRun run)
    {
        if (run is not { RanTests: { } ran })
        {
            return BaselineRedEnd.NotRun;
        }
        if (!ran.Contains(test, StringComparer.Ordinal) || (run.NotExecutedTests ?? []).Contains(test, StringComparer.Ordinal))
        {
            return BaselineRedEnd.Missing;
        }

        return (run.PassedTests ?? []).Contains(test, StringComparer.Ordinal) && !(run.FailedTests ?? []).Contains(test, StringComparer.Ordinal)
            ? BaselineRedEnd.NowGreen
            : BaselineRedEnd.StillRed;
    }

    // AB#914: the listed tests the command's run-start TRX run failed and never passed, read from the
    // host's run-start capture only, never from a later run; empty without a listing or a readable
    // start run that completed. Ids are exact (ordinal): a name differing in case or data row is
    // another test.
    internal static IReadOnlySet<string> BaselineRedOf(KnownTestsListing listing, CriterionRun startRun)
    {
        if (listing is not { Listed: true, Tests.Count: > 0 }
            || startRun is not { TestsRan: > 0, RunAborted: false, RanTests: not null, FailedTests: { Count: > 0 } failedAtStart })
        {
            return NoBaselineRed;
        }

        var failed = failedAtStart.ToHashSet(StringComparer.Ordinal);
        var passed = (startRun.PassedTests ?? []).ToHashSet(StringComparer.Ordinal);
        return listing.Tests.Where(t => failed.Contains(t) && !passed.Contains(t)).ToHashSet(StringComparer.Ordinal);
    }

    private IReadOnlySet<string> BaselineRedFor(string command)
        => _keepsBaselineRed ? BaselineRedOf(_suite.ListingFor(command), _suite.StartRunFor(command)) : NoBaselineRed;

    // AB#909: the run's filter selected no test: it ran none and exited 0 (as VSTest does with an
    // empty TRX), or none of the tests that passed is one the filter names. A run that did not
    // complete (a crashed testhost) says nothing about the filter.
    public static bool SelectedNoTest(CriterionRun run)
        => run is { RunAborted: false }
            && (string.Equals(run.Failure, NoPassedTestMatches, StringComparison.Ordinal)
                || (run.TestsRan == 0 && run.ExitCode == 0 && string.Equals(run.Failure, NoTestPassed, StringComparison.Ordinal)));

    // Why the last grading of this check's command in the current tree generation failed, null
    // when it passed, was never graded, or failed before any reason was recorded (a check
    // without RequireBaselineTests).
    public string FailureOf(ExitCodeCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return string.IsNullOrWhiteSpace(check.Command)
            ? null
            : _failures[check.Command];
    }

    // AB#861: null when the run kept the run-start suite: it exited expected, at least one test
    // ran, and every listed test ran and passed (with no listing, at least one test passed).
    // startRun is the TRX run of the same command at run start. A listed test it skipped
    // (NotExecuted) may stay skipped, one it did not run at all (e.g. NUnit [Explicit]) is not
    // required; a test that ran at start and is skipped now fails. Without a readable startRun
    // that completed (a crashed testhost never reached the rest) every listed test must pass.
    // AB#914: baselineRed (the caller's BaselineRedOf, kept only where startRun failed it too) leaves
    // the must-pass set but must still run, not skipped; a run expected to exit 0 may exit otherwise
    // only when it completed, every test it failed (by each of its names) failed at start too, and
    // its TRX counters agree with its results.
    internal static string BaselineShortfall(CriterionRun run, int expected, KnownTestsListing listing, CriterionRun startRun = null, IReadOnlySet<string> baselineRed = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.TestsRan <= 0)
        {
            return run.Failure is null ? "0 tests ran" : $"0 tests ran ({run.Failure})";
        }

        var red = baselineRed is { Count: > 0 } ? BaselineRedOf(listing, startRun).Where(baselineRed.Contains).ToHashSet(StringComparer.Ordinal) : [];
        if (run.ExitCode != expected)
        {
            if (!OnlyRedAtStartFailed(run, expected, red, startRun))
            {
                return $"the test run exited {run.ExitCode}, expected {expected}";
            }
            if (!run.CountersAgree)
            {
                return $"the test run exited {run.ExitCode} and its TRX counters do not match its results, so the failures cannot be told to be only the tests that failed at the start";
            }
        }
        if (run.Failure is not null)
        {
            return run.Failure;
        }

        var ran = (run.RanTests ?? []).ToHashSet(StringComparer.Ordinal);
        var passed = (run.PassedTests ?? []).ToHashSet(StringComparer.Ordinal);
        if (listing is not { Listed: true, Tests.Count: > 0 })
        {
            return passed.Count > 0
                ? null
                : $"no test passed (the run-start listing was unavailable: {listing?.Failure ?? "none"})";
        }

        var startRan = startRun is { TestsRan: > 0, RunAborted: false, RanTests: { } startRanTests } ? startRanTests.ToHashSet(StringComparer.Ordinal) : null;
        var startPassedOrFailed = startRan is null
            ? null
            : startRan.Except(startRun.NotExecutedTests ?? [], StringComparer.Ordinal).Concat(startRun.PassedTests ?? []).ToHashSet(StringComparer.Ordinal);
        bool NotRunAtStart(string test) => startRan is not null && !startRan.Contains(test);
        bool SkippedAtStart(string test) => startPassedOrFailed is not null && !startPassedOrFailed.Contains(test);

        var baseline = listing.Tests.Distinct(StringComparer.Ordinal).Where(t => !red.Contains(t)).ToList();
        var missing = baseline.Where(t => !ran.Contains(t) && !NotRunAtStart(t)).ToList();
        if (missing.Count > 0)
        {
            return $"baseline tests missing: {Named(missing, baseline.Count)}";
        }

        var skippedNow = (run.NotExecutedTests ?? []).ToHashSet(StringComparer.Ordinal);
        var redGone = red.Where(t => !ran.Contains(t) || skippedNow.Contains(t)).Order(StringComparer.Ordinal).ToList();
        if (redGone.Count > 0)
        {
            return $"tests that already failed at the start no longer run (they must stay and still run): {Named(redGone, red.Count)}";
        }

        var notPassed = baseline.Where(t => !passed.Contains(t) && !SkippedAtStart(t)).ToList();
        return notPassed.Count > 0 ? $"baseline tests did not pass: {Named(notPassed, baseline.Count)}" : null;
    }

    // AB#914: judged per failed result, not per name, since several results (data rows, target
    // frameworks, display names) can share a test name or a Class.Method. Every failed result must
    // carry a baseline-red name (red: listed, failed at start and never passed at start), and no
    // red name may label more failed results now than at start. So a test green at start that
    // shares a name with a failing one is never red, and a test added under a red name and failing
    // is one failed result too many.
    private static bool OnlyRedAtStartFailed(CriterionRun run, int expected, IReadOnlySet<string> red, CriterionRun startRun)
    {
        if (expected != 0
            || red.Count == 0
            || run is not { RunAborted: false, FailedResults: { Count: > 0 } failedNow }
            || startRun is not { FailedResults: { } failedAtStart })
        {
            return false;
        }

        var now = RedResultCounts(failedNow, red, everyResultRed: true);
        var atStart = RedResultCounts(failedAtStart, red, everyResultRed: false);
        return now is not null && now.All(c => atStart.TryGetValue(c.Key, out var start) && c.Value <= start);
    }

    // How many of the results carry each red name; null when everyResultRed and a result carries none.
    private static Dictionary<string, int> RedResultCounts(IReadOnlyList<IReadOnlyList<string>> results, IReadOnlySet<string> red, bool everyResultRed)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var names in results)
        {
            var redNames = (names ?? []).Where(red.Contains).Distinct(StringComparer.Ordinal).ToList();
            if (redNames.Count == 0 && everyResultRed)
            {
                return null;
            }

            foreach (var name in redNames)
            {
                counts[name] = counts.GetValueOrDefault(name) + 1;
            }
        }

        return counts;
    }

    // Runs the command through the launcher (no shell, host secrets scrubbed, the whole process
    // tree in a kill-on-close job: AB#845) with a TRX logger the host appends, writing into a fresh
    // temp directory outside workingDir that is deleted afterwards.
    // AB#879: a resume deletes bin/ and obj/, so a criterion's --no-build / --no-restore are
    // dropped and the run builds what it tests (an up-to-date tree builds as a no-op). The
    // command keeps its own text everywhere else (grading, journal key).
    public static async Task<CriterionRun> RunAsync(IProcessLauncher launcher, string command, string workingDir, TimeSpan timeout, CancellationToken ct)
        => (await RunCapturingAsync(launcher, command is null ? null : AssertionCanary.WithoutBuildSwitches(command), workingDir, timeout, ct).ConfigureAwait(false)).Run;

    // AB#766: RunAsync plus what the launch printed, for the run-start capture (IdeAnt's first
    // observation). Outcome is null when nothing was launched; its output has the lines naming
    // the host's results directory removed, so the prompt matches a run without the logger.
    internal static async Task<(CriterionRun Run, ProcessOutcome Outcome)> RunCapturingAsync(IProcessLauncher launcher, string command, string workingDir, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (TriviallyTrueCriteria.SetsHostOwnedOption(command))
        {
            return (new CriterionRun(-1, false, "the command sets its own logger, results directory or settings"), null);
        }
        if (timeout <= TimeSpan.Zero)
        {
            return (new CriterionRun(-1, false, "timed out: no run time left"), null);
        }

        var resultsDir = Path.Combine(Path.GetTempPath(), "aqueen-criterion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(resultsDir);
        try
        {
            var realResults = WorkingDirPolicy.RealPathOf(resultsDir);
            var realWorkingDir = WorkingDirPolicy.RealPathOf(workingDir);
            if (realResults is null || realWorkingDir is null || WorkingDirPolicy.IsSameOrUnder(realResults, realWorkingDir))
            {
                return (new CriterionRun(-1, false, "the results directory is not outside the working dir"), null);
            }

            // A prefix, not a file name: each test project writes its own TRX
            // (<prefix>_<tfm>_<timestamp>.trx) instead of overwriting one shared file.
            var trxPrefix = Guid.NewGuid().ToString("N");
            var bounded = $"{command.Trim()} --logger \"trx;LogFilePrefix={trxPrefix}\" --results-directory \"{resultsDir}\"";
            var launched = await launcher.RunAsync(ProcessLaunch.ForCommand(bounded, workingDir, timeout), ct).ConfigureAwait(false);
            var outcome = launched with { Stdout = WithoutLinesNaming(launched.Stdout, resultsDir), Stderr = WithoutLinesNaming(launched.Stderr, resultsDir) };
            if (outcome.TimedOut)
            {
                return (new CriterionRun(-1, false, $"timed out after {timeout}"), outcome);
            }

            var (results, readFailure) = ReadTrx(Directory.GetFiles(resultsDir, trxPrefix + "*.trx"));
            var (passed, failure) = readFailure is null ? Grade(results, command) : (false, readFailure);
            return (new CriterionRun(
                outcome.ExitCode,
                passed,
                failure,
                results?.Results ?? 0,
                results is null ? null : [.. results.Ran.Order(StringComparer.Ordinal)],
                results is null ? null : [.. results.Passed.Order(StringComparer.Ordinal)],
                results is null ? null : [.. results.NotExecuted.Order(StringComparer.Ordinal)],
                results?.Aborted ?? false,
                results is null ? null : [.. (results.Failed ?? new HashSet<string>()).Order(StringComparer.Ordinal)],
                CountersAgree: results?.CountersAgree ?? false,
                FailedResults: results?.FailedResults), outcome);
        }
        finally
        {
            try
            {
                Directory.Delete(resultsDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of a temp directory; the verdict is already decided.
            }
        }
    }

    // Passed: across the union of the run's TRX files (one per test project), a test has
    // outcome Passed, and when command filters on test names, a passed test the filter
    // matches. No TRX, or any missing or unreadable one, fails.
    internal static (bool Passed, string Failure) GradeTrx(IReadOnlyCollection<string> trxPaths, string command)
    {
        var (results, failure) = ReadTrx(trxPaths);
        return failure is null ? Grade(results, command) : (false, failure);
    }

    // The union of the run's TRX files; a failure (and null results) when there is none, or
    // any is missing or unreadable.
    internal static (TrxResults Results, string Failure) ReadTrx(IReadOnlyCollection<string> trxPaths)
    {
        ArgumentNullException.ThrowIfNull(trxPaths);
        if (trxPaths.Count == 0)
        {
            return (null, "no TRX was written");
        }

        var count = 0;
        var ran = new HashSet<string>(StringComparer.Ordinal);
        var passed = new HashSet<string>(StringComparer.Ordinal);
        var notExecuted = new HashSet<string>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var failedResults = new List<IReadOnlyList<string>>();
        var aborted = false;
        var countersAgree = true;
        foreach (var trxPath in trxPaths)
        {
            if (!File.Exists(trxPath))
            {
                return (null, "no TRX was written");
            }

            XDocument trx;
            try
            {
                using var reader = XmlReader.Create(trxPath, TrxReaderSettings);
                trx = XDocument.Load(reader);
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                return (null, "a TRX is unreadable: " + ex.Message);
            }

            XNamespace ns = TrxNamespace;
            aborted |= trx.Root?.Element(ns + "ResultSummary")?.Attribute("outcome")?.Value is "Aborted" or "Error" or "Timeout";
            var methodNames = trx.Descendants(ns + "UnitTest")
                .Where(t => t.Attribute("id") is not null)
                .GroupBy(t => (string)t.Attribute("id"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => QualifiedName(g.First(), ns), StringComparer.OrdinalIgnoreCase);
            var (fileResults, filePassed, fileFailed) = (0, 0, 0);
            foreach (var result in trx.Descendants(ns + "UnitTestResult"))
            {
                count++;
                var counted = !IsDataDrivenParent(result, ns);
                fileResults += counted ? 1 : 0;
                var names = TestNames(result, methodNames);
                ran.UnionWith(names);
                if (string.Equals((string)result.Attribute("outcome"), "Passed", StringComparison.Ordinal))
                {
                    filePassed += counted ? 1 : 0;
                    passed.UnionWith(names);
                }
                else if (string.Equals((string)result.Attribute("outcome"), "NotExecuted", StringComparison.Ordinal))
                {
                    notExecuted.UnionWith(names);
                }
                else if (string.Equals((string)result.Attribute("outcome"), "Failed", StringComparison.Ordinal))
                {
                    failed.UnionWith(names);
                    if (counted)
                    {
                        fileFailed++;
                        failedResults.Add(names);
                    }
                }
            }

            countersAgree &= CountersMatch(trx.Root?.Element(ns + "ResultSummary")?.Element(ns + "Counters"), fileResults, filePassed, fileFailed);
        }

        return (new TrxResults(count, ran, passed, notExecuted, aborted, failed, countersAgree, failedResults), null);
    }

    // A data-driven test's parent result, whose rows are its InnerResults: the TRX logger counts
    // the rows, not the parent.
    private static bool IsDataDrivenParent(XElement result, XNamespace ns)
        => string.Equals((string)result.Attribute("resultType"), "DataDrivenTest", StringComparison.Ordinal)
            && result.Element(ns + "InnerResults")?.Elements(ns + "UnitTestResult").Any() == true;

    // AB#914: a TRX rewritten after the logger wrote it (a child of the testhost outliving it) must
    // also rewrite its counters to match, or the excused non-zero exit does not stand.
    private static bool CountersMatch(XElement counters, int results, int passed, int failed)
        => counters is not null
            && Counter(counters, "total") == results
            && Counter(counters, "passed") == passed
            && Counter(counters, "failed") == failed
            && Counter(counters, "executed") is { } executed
            && executed >= passed + failed
            && executed <= results;

    private static int? Counter(XElement counters, string name)
        => int.TryParse((string)counters.Attribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static (bool Passed, string Failure) Grade(TrxResults results, string command)
    {
        if (results.Passed.Count == 0)
        {
            return (false, NoTestPassed);
        }

        // AB#766: a filter the host cannot read (Category=, parentheses, negation) names no test
        // it can check, so it never passes on "some test passed".
        return TriviallyTrueCriteria.Filter(new ExitCodeCheck(command, 0), results.Passed).Verdict switch
        {
            FilterVerdict.MatchesNothing => (false, NoPassedTestMatches),
            FilterVerdict.Undecidable => (false, "the filter cannot be checked against the tests that passed"),
            _ => (true, null),
        };
    }

    private static string WithoutLinesNaming(string text, string path)
        => string.IsNullOrEmpty(text) || !text.Contains(path, StringComparison.OrdinalIgnoreCase)
            ? text
            : string.Join('\n', text.Split('\n').Where(line => !line.Contains(path, StringComparison.OrdinalIgnoreCase)));

    private static string[] TestNames(XElement result, Dictionary<string, string> methodNames)
        => new[]
            {
                (string)result.Attribute("testName"),
                (string)result.Attribute("testId") is { } id && methodNames.TryGetValue(id, out var name) ? name : null,
            }
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToArray();

    private static string QualifiedName(XElement unitTest, XNamespace ns)
        => unitTest.Element(ns + "TestMethod") is { } method
            && (string)method.Attribute("className") is { Length: > 0 } className
            && (string)method.Attribute("name") is { Length: > 0 } methodName
                ? className + "." + methodName
                : (string)unitTest.Attribute("name");

    private static string Named(IReadOnlyList<string> names, int total)
    {
        var shown = string.Join(", ", names.Take(MaxNamedTests));
        var more = names.Count > MaxNamedTests ? $" and {names.Count - MaxNamedTests} more" : string.Empty;
        return $"{shown}{more} ({names.Count} of {total})";
    }

    // AB#881: the loop's exit code describes the tree generation it was recorded at; on a later
    // one (after run_tests, or an action no verify followed) it is unknown, never a pass.
    private int? TestExitCode() => _generation.Value == _testExitCodeGeneration ? _testExitCode : null;

    // strict: the run-start listing is unavailable, so any project file change other than an
    // added PackageReference or ProjectReference counts (ProjectShapes.Violations).
    private IReadOnlyList<string> ProjectViolations(bool strict)
    {
        var key = (strict, _generation.Value);
        if (!_projectViolations.TryGetValue(key, out var violations))
        {
            violations = _suite.Projects.Count == 0 || string.IsNullOrWhiteSpace(_workingDir)
                ? []
                : ProjectShapes.Violations(_suite.Projects, _workingDir, strict);
            _projectViolations[key] = violations;
        }

        return violations;
    }

    private bool Fail(string command, string reason)
    {
        _failures[command] = reason;
        return false;
    }
}
