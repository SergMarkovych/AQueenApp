using System.Globalization;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 D1 items 1 and 3 (AB#875). For each criterion that needs proof (ProvableCriteria), every
// test the agent mapped to it must be a new test (not among the run-start test ids), fail an
// assertion when run alone on the run-start code plus only the run's new test files, and pass
// when run alone on the end state. The red half runs on a host copy (HostTreeCopy) of the end
// state with every file the run wrote put back to its first before-image from the compensation
// log (the log rollback replays), the run's new test files kept, and the files it created
// elsewhere left out. New tests that do not build there (a test of an API that does not exist
// yet) leave the red half unavailable until the neutralised shim (AB#890). Compile-red,
// error-red and not-run never count (AD-3).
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
        var needRed = new List<string>();
        foreach (var test in distinct)
        {
            var refusal = NotANewTest(test, request.RunStart);
            if (refusal is not null)
            {
                verdicts[test] = (RedResult.NotRun, refusal, GreenResult.NotRun, refusal);
                continue;
            }

            var green = await request.Memo.Runs.GetOrRunAsync("green " + test,
                t => SingleTestRun.RunAsync(_launcher, contract.Environment.TestCommand, test, contract.Environment.WorkingDir, noBuild: false, request.RunTimeout, t), ct).ConfigureAwait(false);
            var (greenResult, greenDetail) = green.Status switch
            {
                SingleTestStatus.Passed => (GreenResult.Passed, (string)null),
                SingleTestStatus.NotRun => (GreenResult.NotRun, green.Detail),
                _ => (GreenResult.Failed, green.Detail),
            };
            verdicts[test] = (RedResult.NotRun, greenResult == GreenResult.Passed ? null : "not tried: it does not pass at the end", greenResult, greenDetail);
            if (greenResult == GreenResult.Passed)
            {
                needRed.Add(test);
            }
        }

        if (needRed.Count > 0)
        {
            foreach (var (test, red) in await RedAsync(request, needRed, ct).ConfigureAwait(false))
            {
                var v = verdicts[test];
                verdicts[test] = (red.Red, red.Detail, v.Green, v.GreenDetail);
            }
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

    // The red half of each test, on one copy of the run-start code plus the run's new test files.
    private async Task<List<(string Test, (RedResult Red, string Detail) Result)>> RedAsync(FeatureProofRequest request, IReadOnlyList<string> tests, CancellationToken ct)
    {
        var contract = request.Contract;
        var command = contract.Environment.TestCommand;
        var results = new List<(string, (RedResult, string))>();
        var pending = tests.Where(t => request.Memo.Runs["red " + t] is null).ToList();
        var buildFailure = request.Memo.Builds[RedCopyKey];
        if (pending.Count > 0 && buildFailure is not { Length: > 0 })
        {
            var (copy, failure) = await RunStartCopyAsync(request, ct).ConfigureAwait(false);
            using (copy)
            {
                buildFailure = failure ?? await request.Memo.Builds.GetOrRunAsync(RedCopyKey, t => BuildAsync(command, copy.Tree, request.RunTimeout, t), ct).ConfigureAwait(false);
                if (buildFailure.Length == 0)
                {
                    foreach (var test in pending)
                    {
                        await request.Memo.Runs.GetOrRunAsync("red " + test,
                            t => SingleTestRun.RunAsync(_launcher, command, test, copy.Tree, noBuild: true, request.RunTimeout, t), ct).ConfigureAwait(false);
                    }
                }
            }
        }

        foreach (var test in tests)
        {
            var red = request.Memo.Runs["red " + test];
            results.Add((test, red is null
                ? (RedResult.Unavailable, buildFailure ?? "the code from before the change could not be prepared")
                : red.Status switch
                {
                    SingleTestStatus.AssertionFailed => (RedResult.Assertion, red.Detail),
                    SingleTestStatus.Passed => (RedResult.NotRed, "passed on the code from before the change"),
                    SingleTestStatus.ErrorFailed => (RedResult.ErrorRed, red.Detail),
                    _ => (RedResult.NotRun, red.Detail),
                }));
        }
        return results;
    }

    private const string RedCopyKey = "red-copy build";

    // "" when the copy builds and lists its tests; otherwise why the red half is unavailable.
    // A compile error there is the new tests calling code the run added (the usual case).
    private async Task<string> BuildAsync(string testCommand, string tree, TimeSpan timeout, CancellationToken ct)
    {
        var listing = AssertionCanary.WithoutBuildSwitches(TriviallyTrueCriteria.WithoutFilter(testCommand)).Trim() + " --list-tests";
        var outcome = await _launcher.RunAsync(ProcessLaunch.ForCommand(listing, tree, timeout), ct).ConfigureAwait(false);
        if (outcome.TimedOut)
        {
            return $"the code from before the change with the new tests did not build within {timeout}";
        }
        if (outcome.ExitCode == 0)
        {
            return string.Empty;
        }

        var output = (outcome.Stdout ?? string.Empty) + "\n" + (outcome.Stderr ?? string.Empty);
        return output.Contains("error CS", StringComparison.Ordinal)
            ? ShimNotBuilt
            : $"the code from before the change with the new tests did not build (exit {outcome.ExitCode.ToString(CultureInfo.InvariantCulture)})";
    }

    // A host copy of the end state with the run's writes put back to their first before-image
    // (created files left out), except the run's new test files, which stay as they are now.
    private async Task<(HostTreeCopy Copy, string Failure)> RunStartCopyAsync(FeatureProofRequest request, CancellationToken ct)
    {
        var contract = request.Contract;
        var workingDir = contract.Environment.WorkingDir;
        var roots = TestEditRules.RootsOf(contract);
        if (roots is null || request.Snapshot is null)
        {
            return (null, "the run-start snapshot of the tests is not available, so the new test files cannot be told apart");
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

        bool IsNewTest(string path) => TestEditRules.IsUnderRoots(roots, path) && !request.Snapshot.Contains(path);
        var created = first.Where(e => !e.Value.ExistedBefore && !IsNewTest(e.Key)).Select(e => e.Key).ToHashSet(LedgerDiffSnapshotter.PathKeyComparer);
        var copy = HostTreeCopy.Create(workingDir, "aqueen-red-", created.Contains, out var failure);
        if (copy is null)
        {
            return (null, "the code from before the change could not be copied: " + failure);
        }

        try
        {
            foreach (var (key, entry) in first.Where(e => e.Value.ExistedBefore && !IsNewTest(e.Key)))
            {
                if (!FileEditing.TryEnsureContained(copy.Tree, key, out var target, out _))
                {
                    copy.Dispose();
                    return (null, $"the code from before the change could not be put back ('{key}' is outside the folder)");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target));
                var bytes = entry.PriorContentBase64 is null ? [] : Convert.FromBase64String(entry.PriorContentBase64);
                await File.WriteAllBytesAsync(target, bytes, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            copy.Dispose();
            return (null, "the code from before the change could not be put back: " + ex.Message);
        }

        return (copy, null);
    }
}
