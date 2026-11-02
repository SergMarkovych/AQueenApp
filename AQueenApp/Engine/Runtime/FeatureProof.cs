using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 D1 items 1-3 (AB#875, AB#890). For each criterion that needs proof (ProvableCriteria),
// every test the agent mapped to it must be a new test (not among the run-start test ids), fail an
// assertion in every case when run alone on the run-start code plus only the run's new test
// files (red), pass in every case when run alone on the end state (green), and, run alone on the
// end state with coverage, execute at least one executable line inside a production member the
// run added or changed. A mapped name is a test method; its data rows are all held to that. The
// halves run on fresh host copies built the same way (RunHalfAsync). The red copy matches the
// journaled run-start manifest exactly or is unavailable (RunStartCopyAsync). Cheapest first:
// only when the new tests do not compile there (a test of an API that does not exist yet) does
// the red half run on the shim (ShimCopyAsync): the end state with the body of every production
// member the run added or changed neutralised (IBehaviourShim). A shim that cannot be made or
// does not build leaves the red half unavailable, with the reason; never proven by fallback.
// Compile-red, error-red and not-run never count (AD-3).
// AB#892: a test that keeps state between processes (a marker in a temp or profile folder, the
// registry, a local service) could fail its first run and pass its later ones, red then green
// with no feature. So the red half runs first, k times per test (k is 2 or 3, picked at random per
// proof so a test cannot count to it), each a process on the same copy
// with the same filter, and is red only when every run fails an assertion; green runs once, after.
// Every test process also gets a fresh scratch directory as its TEMP and CLI home (ProofScratch).
public sealed class FeatureProof : IFeatureProof
{
    public const string UnprovenPrefix = "built, tests pass, red half unavailable: ";

    // The red copy did not compile: the new tests call code the run added, so the shim runs.
    internal const string NeedsNewCode = "new tests need the new code";

    internal const string ShimUnavailablePrefix = "the new tests need the new code, and the shim cannot take its behaviour out: ";

    internal const string ShimNotBuiltPrefix = "the new tests need the new code, and its shim did not build: ";

    internal const string ShimCouldNotRebuild = "the new tests need the new code, and the shim could not rebuild ";

    internal const string ShimCouldNotDelegate = "the new tests need the new code, and the shim could not delegate ";

    internal const string DoesNotRunTheChange = "doesn't run your change";

    internal const string CoverageUnavailablePrefix = "coverage unavailable: ";

    // A mapped test that executes no changed line: "coverage: '<test>' doesn't run your change ...".
    internal const string CoveragePrefix = "coverage: ";

    internal const string BuiltPrefix = "built, tests pass, ";

    // AB#892: "<test> didn't fail the same way twice before your change ...".
    internal const string NotStableRed = "didn't fail the same way twice before your change (it may depend on leftover state)";

    // AB#892: the red half's runs per test, chosen per proof from MinRedRuns..MaxRedRuns by an
    // unpredictable source (RandomRedRuns), so a test cannot count its runs to a known number;
    // red only when every one failed an assertion.
    internal const int MinRedRuns = 2;

    internal const int MaxRedRuns = 3;

    private readonly ITestEditPolicy _policy;
    private readonly RunStore _runStore;
    private readonly IProcessLauncher _launcher;
    private readonly IBehaviourShim _shim;
    private readonly ProofScratch _scratch;
    private readonly Func<int> _redRuns;

    // Without DI (tests): the scratch root is ProofScratchOptions.DefaultRoot.
    public FeatureProof(ITestEditPolicy policy, RunStore runStore, IProcessLauncher launcher)
        : this(policy, runStore, launcher, new BehaviourShim(), new ProofScratch(ProofScratchOptions.DefaultRoot, null), RandomRedRuns)
    {
    }

    public FeatureProof(ITestEditPolicy policy, RunStore runStore, IProcessLauncher launcher, IOptions<ProofScratchOptions> scratch, ILogger<FeatureProof> logger)
        : this(policy, runStore, launcher, new BehaviourShim(), new ProofScratch((scratch?.Value ?? new ProofScratchOptions()).RootOrDefault, logger), RandomRedRuns)
    {
    }

    // redRuns: the red runs per test for each proof. A fixed count, below MinRedRuns, or
    // ProofScratch.None only in tests (a deterministic count, or one guard without the other).
    internal FeatureProof(ITestEditPolicy policy, RunStore runStore, IProcessLauncher launcher, IBehaviourShim shim, ProofScratch scratch, Func<int> redRuns)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(shim);
        ArgumentNullException.ThrowIfNull(scratch);
        ArgumentNullException.ThrowIfNull(redRuns);
        _policy = policy;
        _runStore = runStore;
        _launcher = launcher;
        _shim = shim;
        _scratch = scratch;
        _redRuns = redRuns;
    }

    // MinRedRuns or MaxRedRuns, from the OS's cryptographic RNG.
    internal static int RandomRedRuns() => RandomNumberGenerator.GetInt32(MinRedRuns, MaxRedRuns + 1);

    public bool AppliesTo(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return _policy.AllowsNewTests(contract);
    }

    public IReadOnlyList<SuccessCriterion> ProvableCriteria(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var testCommands = contract.ProducerVisibleCriteria()
            .Where(c => !c.ProseOnly && c.Check is ExitCodeCheck { Command: { Length: > 0 } })
            .ToList();
        var feature = testCommands.Where(c => c.Check is ExitCodeCheck { RequireBaselineTests: false }).ToList();
        return feature.Count > 0 ? feature : testCommands;
    }

    // The run's criteria with every criterion the record leaves unproven failed, with the reason:
    // "built, tests pass, red half unavailable: ..." or, for coverage, "built, tests pass, coverage...".
    public static IReadOnlyList<CriterionResult> Apply(IReadOnlyList<CriterionResult> criteria, FeatureProofRecord record)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        ArgumentNullException.ThrowIfNull(record);
        var unproven = record.Criteria.Where(c => !c.Proven).ToDictionary(c => c.CriterionId, c => c.Reason, StringComparer.Ordinal);
        return [.. criteria.Select(c => unproven.TryGetValue(c.CriterionId, out var reason)
            ? new CriterionResult(c.CriterionId, CriterionStatus.Fail, VerdictOf(reason))
            : c)];
    }

    // A criterion's unproven reason as the verdict shows it.
    public static string VerdictOf(string reason)
        => reason is not null && (reason.StartsWith(CoveragePrefix, StringComparison.Ordinal) || reason.StartsWith(CoverageUnavailablePrefix, StringComparison.Ordinal))
            ? BuiltPrefix + reason
            : UnprovenPrefix + reason;

    public async Task<FeatureProofRecord> ProveAsync(FeatureProofRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Contract);
        ArgumentNullException.ThrowIfNull(request.Memo);
        var contract = request.Contract;
        var provable = ProvableCriteria(contract);
        var record = new FeatureProofRecord
        {
            MappingDeclared = request.Mapping is not null,
            OldSuite = request.OldSuite,
            FrozenFiles = FrozenFiles(contract, request.Criteria ?? []),
        };

        if (request.Mapping is null)
        {
            return record with { Criteria = [.. provable.Select(c => Unproven(c.Id, "the agent did not say which new tests prove this criterion (map_tests was not called)"))] };
        }

        var known = provable.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var problems = request.Mapping.Criteria
            .Where(m => !known.Contains(m.CriterionId))
            .Select(m => $"'{m.CriterionId}' is not a criterion that needs tests in this task")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var mapped = provable.SelectMany(c => request.Mapping.TestsOf(c.Id).Select(t => (Criterion: c.Id, Test: t))).ToList();
        var distinct = mapped.Select(m => m.Test).Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count > TestMapping.MaxTests)
        {
            problems.Add($"{distinct.Count.ToString(CultureInfo.InvariantCulture)} tests were mapped; at most {TestMapping.MaxTests.ToString(CultureInfo.InvariantCulture)} are checked");
        }
        if (problems.Count > 0)
        {
            var why = "the test mapping is not valid: " + string.Join("; ", problems);
            return record with { MappingProblems = problems, Criteria = [.. provable.Select(c => Unproven(c.Id, why))] };
        }

        var verdicts = new Dictionary<string, TestVerdict>(StringComparer.Ordinal);
        var candidates = new List<string>();
        foreach (var test in distinct)
        {
            var refusal = NotANewTest(test, request.RunStart);
            if (refusal is null)
            {
                candidates.Add(test);
            }
            else
            {
                verdicts[test] = new TestVerdict(RedResult.NotRun, refusal, RedResult.NotRun, null, ProofMethod.OldCode, GreenResult.NotRun, refusal, null);
            }
        }

        // Red and green run the same way: each on a fresh host copy laid out alike, built once,
        // then each test alone without a rebuild, so a test cannot tell the two apart by where
        // or how it runs. AB#892: red first, k times per test (k is 2 or 3, picked once per proof
        // and recorded as RedRuns, so a resume replays the record with it), then green once, so
        // a test whose first runs leave state that makes later runs pass is not red. A test
        // that passes at the end is run again there with coverage, on the same copy.
        var redRuns = _redRuns();
        ArgumentOutOfRangeException.ThrowIfLessThan(redRuns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(redRuns, MaxRedRuns);
        var proof = new ProofRun(this, request);
        var method = ProofMethod.OldCode;
        var shim = ShimStatus.NotNeeded;
        var reds = await RunHalfAsync(Red, request, candidates, proof.RunStartCopyAsync, null, redRuns, ct).ConfigureAwait(false);
        if (reds.Values.Any(r => r.Outcome is null && string.Equals(r.Unavailable, NeedsNewCode, StringComparison.Ordinal)))
        {
            method = ProofMethod.Shim;
            reds = await RunHalfAsync(ShimHalf, request, candidates, proof.ShimCopyAsync, null, redRuns, ct, proof.ExplainShimBuild).ConfigureAwait(false);
            shim = request.Memo.Builds[ShimHalf + BuildSuffix] is { Length: > 0 } ? ShimStatus.DidNotBuild
                : reds.Values.Any(r => r.Outcome is null) ? ShimStatus.Unavailable
                : ShimStatus.Built;
        }

        var greens = await RunHalfAsync(Green, request, candidates, proof.EndStateCopyAsync, proof.CoverAsync, 1, ct).ConfigureAwait(false);
        foreach (var test in candidates)
        {
            var green = greens[test];
            var (greenResult, greenDetail) = green.Outcome?.Status switch
            {
                null => (GreenResult.NotRun, green.Unavailable),
                SingleTestStatus.Passed => (GreenResult.Passed, (string)null),
                SingleTestStatus.NotRun => (GreenResult.NotRun, green.Outcome.Detail),
                _ => (GreenResult.Failed, green.Outcome.Detail),
            };
            var coverage = greenResult == GreenResult.Passed ? request.Memo.Coverage[CoverageKey(test)] : null;

            var red = reds[test];
            var (redResult, redDetail) = RedOf(red.Outcome, red.Unavailable, method);
            var (againResult, againDetail) = (RedResult.NotRun, (string)null);
            if (redResult == RedResult.Assertion && redRuns > 1)
            {
                // The deciding later run (RedAgain): the first that was not assertion-red, or a run
                // that is missing (fails closed), else the last.
                var failedAt = red.Later.FindIndex(o => o is not { Status: SingleTestStatus.AssertionFailed });
                var decidingRun = failedAt >= 0 ? failedAt + 2 : red.Later.Count < redRuns - 1 ? red.Later.Count + 2 : redRuns;
                var decider = decidingRun - 2 < red.Later.Count ? red.Later[decidingRun - 2] : null;
                (againResult, againDetail) = decider is null ? (RedResult.NotRun, "did not run") : RedOf(decider, null, method);
                if (decider is not { Status: SingleTestStatus.AssertionFailed })
                {
                    var firstRuns = decidingRun == 2 ? "the first run" : $"the first {(decidingRun - 1).ToString(CultureInfo.InvariantCulture)} runs";
                    redDetail = $"{firstRuns} failed an assertion ({red.Outcome.Detail}); run {decidingRun.ToString(CultureInfo.InvariantCulture)} of {redRuns.ToString(CultureInfo.InvariantCulture)} {SecondRun(decider)}";
                    redResult = RedResult.Unstable;
                }
            }

            verdicts[test] = new TestVerdict(redResult, redDetail, againResult, againDetail, method, greenResult, greenDetail, coverage);
        }

        var tests = mapped.Select(m =>
        {
            var v = verdicts[m.Test];
            var (covered, samples, coverageDetail) = CoverageOf(v);
            return new MappedTestProof(m.Test, m.Criterion, v.Red, v.RedDetail, v.Method, v.Green, v.GreenDetail, covered, samples, coverageDetail, v.RedAgain, v.RedAgainDetail);
        }).ToList();
        var criteria = provable.Select(c => Verdict(c.Id, tests.Where(t => string.Equals(t.CriterionId, c.Id, StringComparison.Ordinal)).ToList())).ToList();
        return record with
        {
            Tests = tests,
            Criteria = criteria,
            Shim = shim,
            ShimBuildFailures = shim == ShimStatus.DidNotBuild ? 1 : 0,
            RedRuns = redRuns,
        };
    }

    // One test's halves while the proof runs; Coverage is null when coverage was not tried.
    // RedAgain: the red half's deciding later run (AB#892).
    private sealed record TestVerdict(RedResult Red, string RedDetail, RedResult RedAgain, string RedAgainDetail, ProofMethod Method, GreenResult Green, string GreenDetail, CoverageOutcome Coverage);

    // One red run as the record shows it; outcome null: the half could not run, for unavailable.
    private static (RedResult Result, string Detail) RedOf(SingleTestOutcome outcome, string unavailable, ProofMethod method)
        => outcome?.Status switch
        {
            null => (RedResult.Unavailable, unavailable),
            SingleTestStatus.AssertionFailed => (RedResult.Assertion, outcome.Detail),
            SingleTestStatus.Passed => (RedResult.NotRed, method == ProofMethod.Shim ? "passed on the shim of the change" : "passed on the code from before the change"),
            SingleTestStatus.PartlyFailed => (RedResult.NotRed, outcome.Detail),
            SingleTestStatus.ErrorFailed => (RedResult.ErrorRed, outcome.Detail),
            _ => (RedResult.NotRun, outcome.Detail),
        };

    // What the red half's deciding later run did, after runs that failed an assertion.
    private static string SecondRun(SingleTestOutcome again)
        => again?.Status switch
        {
            null => "did not run",
            SingleTestStatus.Passed => "passed",
            SingleTestStatus.PartlyFailed => "failed only in part (" + again.Detail + ")",
            SingleTestStatus.ErrorFailed => "failed with an error (" + again.Detail + ")",
            SingleTestStatus.NotRun => "did not run (" + again.Detail + ")",
            _ => "failed an assertion",
        };

    private static (int Covered, IReadOnlyList<string> Samples, string Detail) CoverageOf(TestVerdict v)
    {
        if (v.Green != GreenResult.Passed)
        {
            return (0, [], "not tried: it does not pass at the end");
        }

        return v.Coverage switch
        {
            null => (0, [], CoverageUnavailablePrefix + "the coverage run did not happen"),
            { Unavailable: { } why } => (0, [], CoverageUnavailablePrefix + why),
            { Covered: 0 } => (0, [], DoesNotRunTheChange + ": it executed no line of code inside a member the change added or changed (declarations and constants do not count)"),
            var c => (c.Covered, c.Samples, null),
        };
    }

    private static CriterionProof Verdict(string criterionId, IReadOnlyList<MappedTestProof> tests)
    {
        if (tests.Count == 0)
        {
            return Unproven(criterionId, "no new test was mapped to this criterion");
        }

        var weak = tests.FirstOrDefault(t => t.Red != RedResult.Assertion || t.Green != GreenResult.Passed || t.CoveredChangedLines == 0 || t.CoverageDetail is not null);
        return weak is null ? new CriterionProof(criterionId, true, null) : Unproven(criterionId, WhyNot(weak));
    }

    private static string WhyNot(MappedTestProof test)
    {
        if (test.Green != GreenResult.Passed)
        {
            return test.Green == GreenResult.NotRun && test.RedDetail == test.GreenDetail
                ? $"'{test.TestId}' {test.GreenDetail}"
                : $"'{test.TestId}' did not pass when run on its own at the end ({test.GreenDetail})";
        }

        var where = test.Method == ProofMethod.Shim ? "the shim of the change (the code from before the change with the new members added empty)" : "the code from before the change";
        return test.Red switch
        {
            RedResult.Assertion => test.CoverageDetail is { } coverage && coverage.StartsWith(CoverageUnavailablePrefix, StringComparison.Ordinal)
                ? $"{coverage} ('{test.TestId}')"
                : $"{CoveragePrefix}'{test.TestId}' {test.CoverageDetail}",
            RedResult.NotRed when test.RedDetail?.Contains("cases failed", StringComparison.Ordinal) == true
                => $"'{test.TestId}' did not fail on {where} in every case ({test.RedDetail}), so not all of it shows the change",
            RedResult.NotRed => $"'{test.TestId}' already passes on {where}, so it does not show the change",
            RedResult.ErrorRed => $"'{test.TestId}' did not fail an assertion on {where}; it failed with an error (error-red: {test.RedDetail})",
            RedResult.Unavailable => test.RedDetail,
            RedResult.Unstable => $"'{test.TestId}' {NotStableRed}: {test.RedDetail}",
            _ => $"'{test.TestId}' did not run on {where} ({test.RedDetail})",
        };
    }

    private static CriterionProof Unproven(string criterionId, string reason) => new(criterionId, false, reason);

    // Null when testId is a test's full name that was not among the run-start tests. The listing
    // names xUnit tests in full and MSTest / NUnit tests by method name, so a method name the
    // run-start listing holds counts as old (fail closed).
    private static string NotANewTest(string testId, RunStartBaseline start)
    {
        if (!TestMapping.IsFullName(testId))
        {
            return "is not a test's full name (Namespace.Class.Method)";
        }
        if (start is not { TestsListed: true })
        {
            return "cannot be told from the tests that were there at the start: they could not be listed";
        }

        var method = testId[(testId.LastIndexOfAny(['.', '+']) + 1)..];
        var old = start.TestIds
            .Select(id => id.IndexOf('(', StringComparison.Ordinal) is var paren and >= 0 ? id[..paren].Trim() : id.Trim())
            .Any(id => string.Equals(id, testId, StringComparison.Ordinal) || string.Equals(id, method, StringComparison.Ordinal));
        return old ? "was already there at the start; only new tests count" : null;
    }

    private static FrozenFilesProof FrozenFiles(ExecutionContract contract, IReadOnlyList<CriterionResult> criteria)
    {
        var freeze = contract.SuccessCriteria.FirstOrDefault(c => c.Check is ExistingFilesUnchangedCheck);
        var result = freeze is null ? null : criteria.FirstOrDefault(c => string.Equals(c.CriterionId, freeze.Id, StringComparison.Ordinal));
        return result is null
            ? new FrozenFilesProof(false, "the existing test files and build configuration were not checked")
            : new FrozenFilesProof(result.Status == CriterionStatus.Pass, result.Reason);
    }

    private const string Green = "green";

    private const string Red = "red";

    private const string ShimHalf = "shim";

    private const string BuildSuffix = "-copy build";

    // All copies are made under one prefix and laid out alike (HostTreeCopy), so a test cannot
    // tell the green copy from the red one or the shim by its path.
    private const string CopyPrefix = "aqueen-proof-";

    private static string CoverageKey(string test) => "coverage " + test;

    // The memo key of a test's run in a half: "<half> <test>" for the first, "<half>#<n> <test>"
    // for the n-th (AB#892), so each run is memoized on its own.
    private static string RunKey(string half, string test, int run)
        => run == 1 ? half + " " + test : half + "#" + run.ToString(CultureInfo.InvariantCulture) + " " + test;

    // One half's result for a test. Outcome: its first run, null when the half could not run, with
    // Unavailable saying why. Later: its runs 2..n in order (AB#892), empty when there were none.
    private sealed record HalfOutcome(SingleTestOutcome Outcome, List<SingleTestOutcome> Later, string Unavailable);

    // Each test of tests run alone on one copy prepare makes: the copy is built and its tests
    // listed once, then each test runs without a rebuild. runs above 1 (the red half, AB#892):
    // while a test's runs so far all failed an assertion it runs again at once, in a new process
    // on the same copy, up to runs in all. afterPass (when given) runs on the same copy for each
    // test that passed. Memoized per tree generation, each run under its own key.
    private async Task<Dictionary<string, HalfOutcome>> RunHalfAsync(
        string half,
        FeatureProofRequest request,
        IReadOnlyList<string> tests,
        Func<CancellationToken, Task<(HostTreeCopy Copy, string Failure)>> prepare,
        Func<string, HostTreeCopy, CancellationToken, Task<CoverageOutcome>> afterPass,
        int runs,
        CancellationToken ct,
        Func<string, string, string> explainBuild = null)
    {
        var command = request.Contract.Environment.TestCommand;
        var buildKey = half + BuildSuffix;
        var memo = request.Memo.Runs;
        // The next run a test still needs (2..runs), or 0: its runs so far all failed an assertion
        // and one is missing.
        int NextRun(string test)
        {
            for (var run = 2; run <= runs; run++)
            {
                if (memo[RunKey(half, test, run - 1)] is not { Status: SingleTestStatus.AssertionFailed })
                {
                    return 0;
                }
                if (memo[RunKey(half, test, run)] is null)
                {
                    return run;
                }
            }
            return 0;
        }
        bool AgainPending(string test) => NextRun(test) > 0;
        bool AfterPassPending(string test)
            => afterPass is not null && memo[RunKey(half, test, 1)] is { Status: SingleTestStatus.Passed } && request.Memo.Coverage[CoverageKey(test)] is null;
        var pending = tests.Where(t => memo[RunKey(half, t, 1)] is null || AgainPending(t) || AfterPassPending(t)).ToList();
        var unavailable = request.Memo.Builds[buildKey];
        if (pending.Count > 0 && unavailable is not { Length: > 0 })
        {
            var (copy, failure) = await prepare(ct).ConfigureAwait(false);
            using (copy)
            {
                unavailable = failure ?? await request.Memo.Builds.GetOrRunAsync(buildKey, t => BuildAsync(half, command, copy.Tree, request.RunTimeout, explainBuild, t), ct).ConfigureAwait(false);
                if (unavailable.Length == 0)
                {
                    foreach (var test in pending)
                    {
                        Task<SingleTestOutcome> RunOnce(CancellationToken t)
                            => SingleTestRun.RunAsync(_launcher, _scratch, command, test, copy.Tree, noBuild: true, request.RunTimeout, t);
                        await memo.GetOrRunAsync(RunKey(half, test, 1), RunOnce, ct).ConfigureAwait(false);
                        for (var run = NextRun(test); run > 0; run = NextRun(test))
                        {
                            await memo.GetOrRunAsync(RunKey(half, test, run), RunOnce, ct).ConfigureAwait(false);
                        }
                        if (AfterPassPending(test))
                        {
                            await request.Memo.Coverage.GetOrRunAsync(CoverageKey(test), t => afterPass(test, copy, t), ct).ConfigureAwait(false);
                        }
                    }
                }
            }
        }

        return tests.ToDictionary(
            t => t,
            t => new HalfOutcome(
                memo[RunKey(half, t, 1)],
                [.. Enumerable.Range(2, Math.Max(0, runs - 1)).Select(run => memo[RunKey(half, t, run)]).TakeWhile(o => o is not null)],
                unavailable is { Length: > 0 } ? unavailable : "the copy could not be prepared"),
            StringComparer.Ordinal);
    }

    // "" when the copy builds and lists its tests; otherwise why the half is unavailable. On the
    // red copy a compile error is the new tests calling code the run added (the usual case): the
    // shim runs then (NeedsNewCode). explain (tree, output): the reason for a failed build when it
    // can name one, else null.
    private async Task<string> BuildAsync(string half, string testCommand, string tree, TimeSpan timeout, Func<string, string, string> explain, CancellationToken ct)
    {
        var what = half switch
        {
            Red => "the code from before the change with the new tests",
            ShimHalf => "the shim of the change",
            _ => "a fresh copy of the code at the end",
        };
        var listing = AssertionCanary.WithoutBuildSwitches(TriviallyTrueCriteria.WithoutFilter(testCommand)).Trim() + " --list-tests";
        var outcome = await _launcher.RunAsync(ProcessLaunch.ForCommand(listing, tree, timeout), ct).ConfigureAwait(false);
        if (outcome.TimedOut)
        {
            return half == ShimHalf ? ShimNotBuiltPrefix + $"it did not build within {timeout}" : $"{what} did not build within {timeout}";
        }
        if (outcome.ExitCode == 0)
        {
            return string.Empty;
        }

        var output = (outcome.Stdout ?? string.Empty) + "\n" + (outcome.Stderr ?? string.Empty);
        var exit = outcome.ExitCode.ToString(CultureInfo.InvariantCulture);
        return half switch
        {
            Red when output.Contains("error CS", StringComparison.Ordinal) => NeedsNewCode,
            ShimHalf => explain?.Invoke(tree, output) ?? ShimNotBuiltPrefix + (FirstCompileError(output) ?? $"exit {exit}"),
            _ => $"{what} did not build (exit {exit})",
        };
    }

    // "error CSnnnn: message" from the first compile error line, without its path and project.
    private static string FirstCompileError(string output)
    {
        var line = output.Split('\n').FirstOrDefault(l => l.Contains("error CS", StringComparison.Ordinal));
        if (line is null)
        {
            return null;
        }

        var error = line[line.IndexOf("error CS", StringComparison.Ordinal)..].Trim();
        var project = error.LastIndexOf(" [", StringComparison.Ordinal);
        error = project > 0 ? error[..project] : error;
        return error.Length <= 300 ? error : error[..300] + "...";
    }

    // The files every copy is built from, so they differ only in what the run changed through
    // its own records: the run-start manifest (RunStartFiles), the files the run created through
    // the compensation log, and the run's new test files. Anything else the end state holds was
    // made outside the records (by test code run_tests ran, say); it goes into no copy.
    // Stray names those files, which leave the red half unavailable: a test could depend on them.
    private sealed record FilePlan(
        FileBaseline Manifest,
        HashSet<string> ManifestPaths,
        FileBaseline Now,
        Dictionary<string, CompensationEntry> FirstLogged,
        HashSet<string> Created,
        Func<string, bool> IsNewTest,
        IReadOnlyList<string> Stray)
    {
        public bool InManifest(string path) => ManifestPaths.Contains(path);

        // In the green copy and the shim: what the run-start tree held, the run's logged
        // creations, its new tests.
        public bool InEndState(string path) => InManifest(path) || Created.Contains(path) || IsNewTest(path);

        // In the red copy: what the run-start tree held and the run's new tests.
        public bool InRunStart(string path) => InManifest(path) || IsNewTest(path);
    }

    // What the run changed in its production files, read once per proof (ChangeAsync). Texts:
    // the shim of each changed production C# file, by path. Lines: the executable lines inside
    // members the run added or changed, by path. Unsupported: why the shim cannot be made, null
    // when it can.
    private sealed record ChangeSet(
        IReadOnlyDictionary<string, string> Texts,
        IReadOnlyDictionary<string, IReadOnlySet<int>> Lines,
        IReadOnlyDictionary<string, IReadOnlyList<RestoredMember>> Restored,
        string Unsupported);

    // A compile error line: "<file>(<line>,<column>): error CS<n>: <message> [<project>]".
    private static readonly Regex CompileError = new(
        @"^\s*(?<file>.+?)\((?<line>\d+),\d+\): error (?<code>CS\d+): (?<message>.*?)(?: \[[^\]]*\])?\s*$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(1));

    // The member whose run-start body the shim put back and that the first such compile error is
    // in, as the reason the shim did not build; null when no error is in a restored member.
    private static string RestoredMemberError(ChangeSet change, string tree, string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var match = CompileError.Match(line);
            if (!match.Success)
            {
                continue;
            }

            string path;
            try
            {
                path = Path.GetRelativePath(tree, match.Groups["file"].Value.Trim()).Replace('\\', '/');
            }
            catch (ArgumentException)
            {
                continue;
            }
            var number = int.Parse(match.Groups["line"].Value, CultureInfo.InvariantCulture);
            if (change.Restored.TryGetValue(path, out var members) && members.FirstOrDefault(m => m.StartLine <= number && number <= m.EndLine) is { } member)
            {
                var error = $"{match.Groups["code"].Value}: {match.Groups["message"].Value}";
                return member.Delegated
                    ? $"{ShimCouldNotDelegate}{member.Name.Trim('\'')} to the member it replaces ({error})"
                    : $"{ShimCouldNotRebuild}{member.Name.Trim('\'')}'s old behaviour in its new signature ({error})";
            }
        }
        return null;
    }

    // One proof's copies and its reading of the change, each made at most once.
    // Not thread-safe: the halves run one after another.
    private sealed class ProofRun(FeatureProof owner, FeatureProofRequest request)
    {
        private (FilePlan Plan, string Failure)? _plan;
        private (ChangeSet Change, string Failure)? _change;

        private async Task<(FilePlan Plan, string Failure)> PlanAsync(CancellationToken ct)
            => _plan ??= await owner.PlanAsync(request, ct).ConfigureAwait(false);

        private async Task<(ChangeSet Change, string Failure)> ChangeAsync(CancellationToken ct)
            => _change ??= await owner.ChangeAsync(request, await PlanAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        public async Task<(HostTreeCopy Copy, string Failure)> EndStateCopyAsync(CancellationToken ct)
            => EndStateCopy(request, await PlanAsync(ct).ConfigureAwait(false));

        public async Task<(HostTreeCopy Copy, string Failure)> RunStartCopyAsync(CancellationToken ct)
            => await owner.RunStartCopyAsync(request, await PlanAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        public async Task<(HostTreeCopy Copy, string Failure)> ShimCopyAsync(CancellationToken ct)
            => await owner.ShimCopyAsync(request, await PlanAsync(ct).ConfigureAwait(false), await ChangeAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        // Called only after ShimCopyAsync read the change.
        public string ExplainShimBuild(string tree, string output)
            => _change is { Change: { } change } ? RestoredMemberError(change, tree, output) : null;

        public async Task<CoverageOutcome> CoverAsync(string test, HostTreeCopy copy, CancellationToken ct)
        {
            var (change, failure) = await ChangeAsync(ct).ConfigureAwait(false);
            return change is null
                ? new CoverageOutcome(0, [], failure)
                : await SingleTestCoverage.RunAsync(owner._launcher, owner._scratch, request.Contract.Environment.TestCommand, test, copy.Tree, change.Lines, request.RunTimeout, ct).ConfigureAwait(false);
        }
    }

    private async Task<(FilePlan Plan, string Failure)> PlanAsync(FeatureProofRequest request, CancellationToken ct)
    {
        var contract = request.Contract;
        var roots = TestEditRules.RootsOf(contract);
        if (roots is null || request.Snapshot is null)
        {
            return (null, "the run-start snapshot of the tests is not available, so the new test files cannot be told apart");
        }
        if (request.RunStartFiles is null)
        {
            return (null, "the task did not record its files at the start, so the code from before the change cannot be rebuilt");
        }

        var manifest = FileBaseline.FromHashes(request.RunStartFiles);
        var now = FileBaseline.Capture(contract.Environment.WorkingDir, _ => true);
        if (manifest.IsOverEntryLimit || now.IsOverEntryLimit)
        {
            return (null, "the folder has too many files to rebuild the code from before the change");
        }

        var log = await _runStore.ReadCompensationLogAsync(contract.RunId, ct).ConfigureAwait(false);
        var first = new Dictionary<string, CompensationEntry>(LedgerDiffSnapshotter.PathKeyComparer);
        foreach (var entry in log.Where(e => !string.IsNullOrEmpty(e.FilePath)))
        {
            var key = LedgerDiffSnapshotter.NormalizePathKey(entry.FilePath);
            if (key.Length > 0)
            {
                first.TryAdd(key, entry);
            }
        }

        var snapshot = request.Snapshot;
        bool IsNewTest(string path) => TestEditRules.IsUnderRoots(roots, path) && !snapshot.Contains(path);
        var created = first.Where(e => !e.Value.ExistedBefore).Select(e => e.Key).ToHashSet(LedgerDiffSnapshotter.PathKeyComparer);
        var inManifest = new HashSet<string>(manifest.Hashes.Keys, LedgerDiffSnapshotter.PathKeyComparer);
        var stray = now.Hashes.Keys
            .Where(p => !inManifest.Contains(p) && !created.Contains(p) && !IsNewTest(p))
            .Order(StringComparer.Ordinal)
            .ToList();
        return (new FilePlan(manifest, inManifest, now, first, created, IsNewTest, stray), null);
    }

    // The green copy: the end state, limited to the files the plan holds (the same rule as the
    // red copy, so a file made outside the records is in neither).
    private static (HostTreeCopy Copy, string Failure) EndStateCopy(FeatureProofRequest request, (FilePlan Plan, string Failure) planned)
    {
        var (plan, failure) = planned;
        if (plan is null)
        {
            return (null, failure);
        }

        var copy = HostTreeCopy.Create(request.Contract.Environment.WorkingDir, CopyPrefix, path => !plan.InEndState(path), out var copyFailure);
        return copy is null ? (null, "a fresh copy of the code at the end could not be made: " + copyFailure) : (copy, null);
    }

    private static string StrayFailure(FilePlan plan)
        => $"'{plan.Stray[0]}' was made outside the task's records (by test code, say), and a test could depend on it, so the code from before and after the change cannot be compared";

    private static string NotUndoable(string path)
        => $"'{path}' changed in a way the task's records cannot undo (it is not as it was at the start), so the code from before the change cannot be rebuilt";

    // The red copy: every file exactly as the run-start manifest records it, plus only the run's
    // new test files. A file the end state still holds unchanged is copied; one the run changed is
    // put back from its first before-image in the compensation log, and only when that image
    // hashes to the manifest's entry. A file changed outside the log, one the log cannot put
    // back, or any file made outside the records (Stray) leaves the red half unavailable: the two
    // halves would not compare the same files, so nothing is proven.
    private async Task<(HostTreeCopy Copy, string Failure)> RunStartCopyAsync(FeatureProofRequest request, (FilePlan Plan, string Failure) planned, CancellationToken ct)
    {
        var (plan, planFailure) = planned;
        if (plan is null)
        {
            return (null, planFailure);
        }
        if (plan.Stray.Count > 0)
        {
            return (null, StrayFailure(plan));
        }

        var restore = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, hash) in plan.Manifest.Hashes.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (plan.Now.Hashes.TryGetValue(path, out var current) && string.Equals(current, hash, StringComparison.Ordinal))
            {
                continue;
            }

            var before = VerifiedBeforeImage(plan, path, hash);
            if (before is null)
            {
                return (null, NotUndoable(path));
            }

            restore[path] = before;
        }

        var copy = HostTreeCopy.Create(request.Contract.Environment.WorkingDir, CopyPrefix, path => !plan.InRunStart(path), out var failure);
        if (copy is null)
        {
            return (null, "the code from before the change could not be copied: " + failure);
        }

        var written = await WriteIntoAsync(copy, restore.Select(e => (e.Key, e.Value)), ct).ConfigureAwait(false);
        return written is null ? (copy, null) : (null, "the code from before the change could not be put back" + written);
    }

    // The shim: the end-state copy (the green copy's files) with each changed production C# file
    // replaced by its shim (ChangeSet.Texts). Unavailable when files were made outside the
    // records (as the red copy), when the change cannot be read back, or when the shim cannot
    // neutralise it (ChangeSet.Unsupported).
    private async Task<(HostTreeCopy Copy, string Failure)> ShimCopyAsync(
        FeatureProofRequest request,
        (FilePlan Plan, string Failure) planned,
        (ChangeSet Change, string Failure) read,
        CancellationToken ct)
    {
        var (plan, planFailure) = planned;
        if (plan is null)
        {
            return (null, planFailure);
        }
        if (plan.Stray.Count > 0)
        {
            return (null, StrayFailure(plan));
        }

        var (change, failure) = read;
        if (change is null)
        {
            return (null, failure);
        }
        if (change.Unsupported is not null)
        {
            return (null, ShimUnavailablePrefix + change.Unsupported);
        }

        var copy = HostTreeCopy.Create(request.Contract.Environment.WorkingDir, CopyPrefix, path => !plan.InEndState(path), out var copyFailure);
        if (copy is null)
        {
            return (null, "the shim of the change could not be copied: " + copyFailure);
        }

        var files = change.Texts.Select(e => (e.Key, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(e.Value)));
        var written = await WriteIntoAsync(copy, files, ct).ConfigureAwait(false);
        return written is null ? (copy, null) : (null, "the shim of the change could not be written" + written);
    }

    // Writes each file into the copy; null when all were written, else why not (the copy is
    // disposed then).
    private static async Task<string> WriteIntoAsync(HostTreeCopy copy, IEnumerable<(string Path, byte[] Bytes)> files, CancellationToken ct)
    {
        try
        {
            foreach (var (path, bytes) in files)
            {
                if (!FileEditing.TryEnsureContained(copy.Tree, path, out var target, out _))
                {
                    copy.Dispose();
                    return $" ('{path}' is outside the folder)";
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target));
                await File.WriteAllBytesAsync(target, bytes, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            copy.Dispose();
            return ": " + ex.Message;
        }

        return null;
    }

    // Every production file the run created, changed or deleted (not the new test files), each
    // C# one compared with its run-start content (the manifest-verified first before-image) by
    // the shim. A file whose run-start content cannot be read back fails the whole reading, as
    // the red copy does. A changed non-C# production file, a changed existing test file or a link
    // makes the shim unsupported. A deleted C# file is passed with its run-start content only, so
    // a member moved out of it is matched to its old body.
    private async Task<(ChangeSet Change, string Failure)> ChangeAsync(FeatureProofRequest request, (FilePlan Plan, string Failure) planned, CancellationToken ct)
    {
        var (plan, planFailure) = planned;
        if (plan is null)
        {
            return (null, planFailure);
        }

        var roots = TestEditRules.RootsOf(request.Contract);
        var workingDir = request.Contract.Environment.WorkingDir;
        var sources = new List<ShimSource>();
        var unchanged = new List<string>();
        string unsupported = null;
        var paths = plan.Manifest.Hashes.Keys
            .Concat(plan.Now.Hashes.Keys.Where(p => !plan.InManifest(p) && plan.InEndState(p)))
            .Order(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (plan.IsNewTest(path))
            {
                continue;
            }

            var had = plan.Manifest.Hashes.TryGetValue(path, out var startHash);
            var has = plan.Now.Hashes.TryGetValue(path, out var endHash);
            if (had && has && string.Equals(startHash, endHash, StringComparison.Ordinal))
            {
                if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !TestEditRules.IsUnderRoots(roots, path) && !startHash.StartsWith("link:", StringComparison.Ordinal))
                {
                    var (text, failure) = await ReadVerifiedAsync(workingDir, path, endHash, ct).ConfigureAwait(false);
                    if (text is null)
                    {
                        return (null, failure);
                    }
                    unchanged.Add(text);
                }
                continue;
            }

            var what = !had ? "created" : has ? "changed" : "deleted";
            if (TestEditRules.IsUnderRoots(roots, path))
            {
                unsupported ??= $"the run {what} the existing test file '{path}'";
                continue;
            }
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                unsupported ??= $"'{path}' is not C# and the run {what} it, so its new behaviour cannot be taken out";
                continue;
            }
            if ((endHash?.StartsWith("link:", StringComparison.Ordinal) ?? false) || (startHash?.StartsWith("link:", StringComparison.Ordinal) ?? false))
            {
                unsupported ??= $"'{path}' is a link";
                continue;
            }

            string startText = null;
            if (had)
            {
                var before = VerifiedBeforeImage(plan, path, startHash);
                if (before is null)
                {
                    return (null, NotUndoable(path));
                }
                startText = Decode(before);
            }

            string endText = null;
            if (has)
            {
                var (text, failure) = await ReadVerifiedAsync(workingDir, path, endHash, ct).ConfigureAwait(false);
                if (text is null)
                {
                    return (null, failure);
                }
                endText = text;
            }

            sources.Add(new ShimSource(path, startText, endText));
        }

        var shimmed = _shim.Neutralise(sources, unchanged);
        var texts = new Dictionary<string, string>(LedgerDiffSnapshotter.PathKeyComparer);
        var lines = new Dictionary<string, IReadOnlySet<int>>(LedgerDiffSnapshotter.PathKeyComparer);
        var restored = new Dictionary<string, IReadOnlyList<RestoredMember>>(LedgerDiffSnapshotter.PathKeyComparer);
        foreach (var file in shimmed.Files)
        {
            lines[file.Path] = file.ChangedLines.ToHashSet();
            restored[file.Path] = file.Restored;
            if (file.Text is not null)
            {
                texts[file.Path] = file.Text;
            }
        }

        return (new ChangeSet(texts, lines, restored, unsupported ?? shimmed.Unsupported), null);
    }

    // The working-tree file's text when its bytes hash to hash; else null with why not.
    private static async Task<(string Text, string Failure)> ReadVerifiedAsync(string workingDir, string path, string hash, CancellationToken ct)
    {
        if (!FileEditing.TryEnsureContained(workingDir, path, out var full, out _))
        {
            return (null, $"'{path}' is outside the folder");
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(full, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"'{path}' could not be read: {ex.Message}");
        }

        return string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), hash, StringComparison.Ordinal)
            ? (Decode(bytes), null)
            : (null, $"'{path}' changed while the change was being proven");
    }

    private static string Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    // The first before-image the compensation log holds for path when it hashes to the manifest's
    // entry; null otherwise (no image, the file did not exist then, unreadable, or different).
    private static byte[] VerifiedBeforeImage(FilePlan plan, string path, string hash)
    {
        if (!plan.FirstLogged.TryGetValue(path, out var logged) || !logged.ExistedBefore)
        {
            return null;
        }

        byte[] before;
        try
        {
            before = logged.PriorContentBase64 is null ? [] : Convert.FromBase64String(logged.PriorContentBase64);
        }
        catch (FormatException)
        {
            return null;
        }

        return string.Equals(Convert.ToHexString(SHA256.HashData(before)), hash, StringComparison.Ordinal) ? before : null;
    }
}
