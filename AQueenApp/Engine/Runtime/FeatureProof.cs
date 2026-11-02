using System.Globalization;
using System.Security.Cryptography;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 D1 items 1 and 3 (AB#875). For each criterion that needs proof (ProvableCriteria), every
// test the agent mapped to it must be a new test (not among the run-start test ids), fail an
// assertion in every case when run alone on the run-start code plus only the run's new test
// files (red), and pass in every case when run alone on the end state (green). A mapped name is
// a test method; its data rows are all held to that. Both halves run on fresh host copies built
// the same way (RunHalfAsync). The red copy matches the journaled run-start manifest exactly or
// is unavailable (RunStartCopyAsync). New tests that do not build there (a test of an API that
// does not exist yet) leave the red half unavailable until the neutralised shim (AB#890).
// Compile-red, error-red and not-run never count (AD-3).
public sealed class FeatureProof : IFeatureProof
{
    public const string UnprovenPrefix = "built, tests pass, red half unavailable: ";

    internal const string ShimNotBuilt = "new tests need the new code (shim not built yet, AB#890)";

    private readonly ITestEditPolicy _policy;
    private readonly RunStore _runStore;
    private readonly IProcessLauncher _launcher;

    public FeatureProof(ITestEditPolicy policy, RunStore runStore, IProcessLauncher launcher)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(launcher);
        _policy = policy;
        _runStore = runStore;
        _launcher = launcher;
    }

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

    // The run's criteria with every criterion the record leaves unproven failed, with the reason.
    public static IReadOnlyList<CriterionResult> Apply(IReadOnlyList<CriterionResult> criteria, FeatureProofRecord record)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        ArgumentNullException.ThrowIfNull(record);
        var unproven = record.Criteria.Where(c => !c.Proven).ToDictionary(c => c.CriterionId, c => c.Reason, StringComparer.Ordinal);
        return [.. criteria.Select(c => unproven.TryGetValue(c.CriterionId, out var reason)
            ? new CriterionResult(c.CriterionId, CriterionStatus.Fail, UnprovenPrefix + reason)
            : c)];
    }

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

        var verdicts = new Dictionary<string, (RedResult Red, string RedDetail, GreenResult Green, string GreenDetail)>(StringComparer.Ordinal);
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
                verdicts[test] = (RedResult.NotRun, refusal, GreenResult.NotRun, refusal);
            }
        }

        // Green and red run the same way: each on a fresh host copy laid out alike, built once,
        // then each test alone without a rebuild, so a test cannot tell the two apart by where
        // or how it runs. Green first: a test that does not pass at the end needs no red half.
        var greens = await RunHalfAsync(Green, request, candidates, EndStateCopyAsync, ct).ConfigureAwait(false);
        var needRed = new List<string>();
        foreach (var test in candidates)
        {
            var (green, unavailable) = greens[test];
            var (greenResult, greenDetail) = green?.Status switch
            {
                null => (GreenResult.NotRun, unavailable),
                SingleTestStatus.Passed => (GreenResult.Passed, (string)null),
                SingleTestStatus.NotRun => (GreenResult.NotRun, green.Detail),
                _ => (GreenResult.Failed, green.Detail),
            };
            verdicts[test] = (RedResult.NotRun, "not tried: it does not pass at the end", greenResult, greenDetail);
            if (greenResult == GreenResult.Passed)
            {
                needRed.Add(test);
            }
        }

        var reds = await RunHalfAsync(Red, request, needRed, RunStartCopyAsync, ct).ConfigureAwait(false);
        foreach (var test in needRed)
        {
            var (red, unavailable) = reds[test];
            var (redResult, redDetail) = red?.Status switch
            {
                null => (RedResult.Unavailable, unavailable),
                SingleTestStatus.AssertionFailed => (RedResult.Assertion, red.Detail),
                SingleTestStatus.Passed => (RedResult.NotRed, "passed on the code from before the change"),
                SingleTestStatus.PartlyFailed => (RedResult.NotRed, red.Detail),
                SingleTestStatus.ErrorFailed => (RedResult.ErrorRed, red.Detail),
                _ => (RedResult.NotRun, red.Detail),
            };
            var v = verdicts[test];
            verdicts[test] = (redResult, redDetail, v.Green, v.GreenDetail);
        }

        var tests = mapped.Select(m =>
        {
            var v = verdicts[m.Test];
            return new MappedTestProof(m.Test, m.Criterion, v.Red, v.RedDetail, ProofMethod.OldCode, v.Green, v.GreenDetail);
        }).ToList();
        var criteria = provable.Select(c => Verdict(c.Id, tests.Where(t => string.Equals(t.CriterionId, c.Id, StringComparison.Ordinal)).ToList())).ToList();
        return record with { Tests = tests, Criteria = criteria };
    }

    private static CriterionProof Verdict(string criterionId, IReadOnlyList<MappedTestProof> tests)
    {
        if (tests.Count == 0)
        {
            return Unproven(criterionId, "no new test was mapped to this criterion");
        }

        var weak = tests.FirstOrDefault(t => t.Red != RedResult.Assertion || t.Green != GreenResult.Passed);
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

        return test.Red switch
        {
            RedResult.NotRed when test.RedDetail?.Contains("cases failed", StringComparison.Ordinal) == true
                => $"'{test.TestId}' did not fail on the code from before the change in every case ({test.RedDetail}), so not all of it shows the change",
            RedResult.NotRed => $"'{test.TestId}' already passes on the code from before the change, so it does not show the change",
            RedResult.ErrorRed => $"'{test.TestId}' did not fail an assertion on the code from before the change; it failed with an error (error-red: {test.RedDetail})",
            RedResult.Unavailable => test.RedDetail,
            _ => $"'{test.TestId}' did not run on the code from before the change ({test.RedDetail})",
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

    // Both copies are made under one prefix and laid out alike (HostTreeCopy), so a test cannot
    // tell the green copy from the red one by its path.
    private const string CopyPrefix = "aqueen-proof-";

    // Each test of tests run alone on one copy prepare makes: the copy is built and its tests
    // listed once, then each test runs without a rebuild. Memoized per tree generation. Outcome:
    // null when the half could not run, with Unavailable saying why.
    private async Task<Dictionary<string, (SingleTestOutcome Outcome, string Unavailable)>> RunHalfAsync(
        string half,
        FeatureProofRequest request,
        IReadOnlyList<string> tests,
        Func<FeatureProofRequest, CancellationToken, Task<(HostTreeCopy Copy, string Failure)>> prepare,
        CancellationToken ct)
    {
        var command = request.Contract.Environment.TestCommand;
        var buildKey = half + "-copy build";
        var pending = tests.Where(t => request.Memo.Runs[half + " " + t] is null).ToList();
        var unavailable = request.Memo.Builds[buildKey];
        if (pending.Count > 0 && unavailable is not { Length: > 0 })
        {
            var (copy, failure) = await prepare(request, ct).ConfigureAwait(false);
            using (copy)
            {
                unavailable = failure ?? await request.Memo.Builds.GetOrRunAsync(buildKey, t => BuildAsync(half, command, copy.Tree, request.RunTimeout, t), ct).ConfigureAwait(false);
                if (unavailable.Length == 0)
                {
                    foreach (var test in pending)
                    {
                        await request.Memo.Runs.GetOrRunAsync(half + " " + test,
                            t => SingleTestRun.RunAsync(_launcher, command, test, copy.Tree, noBuild: true, request.RunTimeout, t), ct).ConfigureAwait(false);
                    }
                }
            }
        }

        return tests.ToDictionary(
            t => t,
            t => (request.Memo.Runs[half + " " + t], unavailable is { Length: > 0 } ? unavailable : "the copy could not be prepared"),
            StringComparer.Ordinal);
    }

    // "" when the copy builds and lists its tests; otherwise why the half is unavailable. On the
    // red copy a compile error is the new tests calling code the run added (the usual case).
    private async Task<string> BuildAsync(string half, string testCommand, string tree, TimeSpan timeout, CancellationToken ct)
    {
        var what = string.Equals(half, Red, StringComparison.Ordinal) ? "the code from before the change with the new tests" : "a fresh copy of the code at the end";
        var listing = AssertionCanary.WithoutBuildSwitches(TriviallyTrueCriteria.WithoutFilter(testCommand)).Trim() + " --list-tests";
        var outcome = await _launcher.RunAsync(ProcessLaunch.ForCommand(listing, tree, timeout), ct).ConfigureAwait(false);
        if (outcome.TimedOut)
        {
            return $"{what} did not build within {timeout}";
        }
        if (outcome.ExitCode == 0)
        {
            return string.Empty;
        }

        var output = (outcome.Stdout ?? string.Empty) + "\n" + (outcome.Stderr ?? string.Empty);
        return string.Equals(half, Red, StringComparison.Ordinal) && output.Contains("error CS", StringComparison.Ordinal)
            ? ShimNotBuilt
            : $"{what} did not build (exit {outcome.ExitCode.ToString(CultureInfo.InvariantCulture)})";
    }

    // The files both copies are built from, so they differ only in what the run changed through
    // its own records: the run-start manifest (RunStartFiles), the files the run created through
    // the compensation log, and the run's new test files. Anything else the end state holds was
    // made outside the records (by test code run_tests ran, say); it goes into neither copy.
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

        // In the green copy: what the run-start tree held, the run's logged creations, its new tests.
        public bool InEndState(string path) => InManifest(path) || Created.Contains(path) || IsNewTest(path);

        // In the red copy: what the run-start tree held and the run's new tests.
        public bool InRunStart(string path) => InManifest(path) || IsNewTest(path);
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
    private async Task<(HostTreeCopy Copy, string Failure)> EndStateCopyAsync(FeatureProofRequest request, CancellationToken ct)
    {
        var (plan, failure) = await PlanAsync(request, ct).ConfigureAwait(false);
        if (plan is null)
        {
            return (null, failure);
        }

        var copy = HostTreeCopy.Create(request.Contract.Environment.WorkingDir, CopyPrefix, path => !plan.InEndState(path), out var copyFailure);
        return copy is null ? (null, "a fresh copy of the code at the end could not be made: " + copyFailure) : (copy, null);
    }

    // The red copy: every file exactly as the run-start manifest records it, plus only the run's
    // new test files. A file the end state still holds unchanged is copied; one the run changed is
    // put back from its first before-image in the compensation log, and only when that image
    // hashes to the manifest's entry. A file changed outside the log, one the log cannot put
    // back, or any file made outside the records (Stray) leaves the red half unavailable: the two
    // halves would not compare the same files, so nothing is proven.
    private async Task<(HostTreeCopy Copy, string Failure)> RunStartCopyAsync(FeatureProofRequest request, CancellationToken ct)
    {
        var (plan, planFailure) = await PlanAsync(request, ct).ConfigureAwait(false);
        if (plan is null)
        {
            return (null, planFailure);
        }
        if (plan.Stray.Count > 0)
        {
            return (null, $"'{plan.Stray[0]}' was made outside the task's records (by test code, say), and a test could depend on it, so the code from before and after the change cannot be compared");
        }

        var restore = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, hash) in plan.Manifest.Hashes.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (plan.Now.Hashes.TryGetValue(path, out var current) && string.Equals(current, hash, StringComparison.Ordinal))
            {
                continue;
            }

            var before = BeforeImage(plan.FirstLogged, path);
            if (before is null || !string.Equals(Convert.ToHexString(SHA256.HashData(before)), hash, StringComparison.Ordinal))
            {
                return (null, $"'{path}' changed in a way the task's records cannot undo (it is not as it was at the start), so the code from before the change cannot be rebuilt");
            }

            restore[path] = before;
        }

        var copy = HostTreeCopy.Create(request.Contract.Environment.WorkingDir, CopyPrefix, path => !plan.InRunStart(path), out var failure);
        if (copy is null)
        {
            return (null, "the code from before the change could not be copied: " + failure);
        }

        try
        {
            foreach (var (path, bytes) in restore)
            {
                if (!FileEditing.TryEnsureContained(copy.Tree, path, out var target, out _))
                {
                    copy.Dispose();
                    return (null, $"the code from before the change could not be put back ('{path}' is outside the folder)");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target));
                await File.WriteAllBytesAsync(target, bytes, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            copy.Dispose();
            return (null, "the code from before the change could not be put back: " + ex.Message);
        }

        return (copy, null);
    }

    // The first before-image the compensation log holds for path, null when it has none, the
    // file did not exist then, or the image is unreadable.
    private static byte[] BeforeImage(Dictionary<string, CompensationEntry> first, string path)
    {
        if (!first.TryGetValue(path, out var logged) || !logged.ExistedBefore)
        {
            return null;
        }

        try
        {
            return logged.PriorContentBase64 is null ? [] : Convert.FromBase64String(logged.PriorContentBase64);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
