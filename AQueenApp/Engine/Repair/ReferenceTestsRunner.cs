using System.Text.Json;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Repair;

// Production IReferenceTestsRunner. For each SuccessCriterion with a
// ReferenceTestsCheck, this runner:
//   1. Validates the contract (sandbox-leak invariant from phase 1).
//   2. Asks IReferenceTestsPolicy (AB#818) whether the source may be copied and
//      the command run; a refusal fails the criterion before anything is copied
//      or started.
//   3. AB#863: compares the project files with the run-start capture (ProjectShapes,
//      strict: nothing listed the hidden suite at run start); a project file, or a
//      <project>.csproj.user, that changed which tests are built or run fails the
//      criterion, as does a capture that cannot be read.
//   4. AB#863: takes the expected test ids on the host, from a copy of the run-start tree
//      (RunStartTree: the step-0 manifest and the compensation log, as the feature proof's
//      red copy) with the hidden suite mirrored into its tests/, listed with
//      `<command> --list-tests` through the launcher. The agent's tree contributes nothing
//      to the expected set, so test code that owns discovery, or a build file written
//      outside the write tools, cannot shrink it. No manifest, a copy that cannot be
//      rebuilt, or a listing that fails or names no test fails the criterion.
//   5. Mirrors the contents of `Source` into `<workingDir>/tests/`
//      (overwriting agent-authored tests), skipping symlinks / junctions and
//      refusing any target that resolves outside the working dir.
//   6. Runs the allowed command through the process launcher with the host's TRX logger
//      (CriterionCommands.RunAsync: no shell, host secrets removed from the child
//      environment, the whole process tree in a kill-on-close job, AB#845) with
//      `<workingDir>` as cwd, each launch bounded by the criterion-run cap
//      (ContractBudgets:CriterionRunTimeoutMinutes).
//   7. Passes only on positive evidence: the run exited `Expected` (0), its TRX is
//      readable and complete, and every host-listed test ran and passed in it (tests the
//      agent added may run too). Anything else, a timeout or an unreadable TRX included,
//      fails the criterion with the reason (a count, never a hidden test's name).
//   8. AB#868: then runs the assertion canary (AssertionCanary) on a copy of the tree;
//      a canary that does not hold fails the criterion.
//
// Why mirror-into-existing-tests/ rather than running from `Source` in
// place: the agent's working tree carries the project file + src/ tree
// that `dotnet test` needs; the reference set is just the verification
// suite. Running tests from a separate dir would need to drag the project
// structure with it.
//
// One-shot: this runs ONCE at run end. The ordering — after the Ant's
// last action is dispatched, before the Outcome is finalized — means the
// agent cannot observe the hidden tests via list_files mid-run.
public sealed class ReferenceTestsRunner(
    IReferenceTestsPolicy policy,
    IOptions<ContractCompilerOptions> compilerOptions,
    ILogger<ReferenceTestsRunner> logger,
    IOptions<ContractBudgetOptions> budgets = null,
    IProcessLauncher launcher = null,
    RunStore runStore = null,
    IKnownTestsLister lister = null) : IReferenceTestsRunner
{
    private const string HostCopyPrefix = "aqueen-reference-";

    private static readonly EnumerationOptions MirrorEnumeration = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
    };

    private readonly IReferenceTestsPolicy _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    private readonly IReadOnlyDictionary<ActionKind, ActionCapability> _capabilities =
        (compilerOptions ?? throw new ArgumentNullException(nameof(compilerOptions))).Value.RequireActionCapabilities();
    private readonly ILogger<ReferenceTestsRunner> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TimeSpan _timeout = (budgets?.Value ?? new ContractBudgetOptions()).CriterionRunTimeout;
    private readonly IProcessLauncher _launcher = launcher ?? ProcessLauncher.Shared;
    private readonly RunStore _runStore = runStore;
    private readonly IKnownTestsLister _lister = lister ?? new DotnetKnownTestsLister(budgets, NullLogger<DotnetKnownTestsLister>.Instance, launcher);

    // No holdout roots: any reference-test criterion fails. For call sites built
    // without DI whose contracts carry no reference tests.
    public ReferenceTestsRunner()
        : this(ReferenceTestsPolicy.Disabled, Options.Create(new ContractCompilerOptions()), NullLogger<ReferenceTestsRunner>.Instance)
    {
    }

    public async Task<IReadOnlyList<CriterionResult>> RunAsync(
        ExecutionContract contract,
        IReadOnlyList<CriterionResult> antCriteriaResults,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(antCriteriaResults);

        // Pass-through for contracts without reference-test criteria.
        var hasReferenceTests = contract.SuccessCriteria.Any(c => c.Check is ReferenceTestsCheck);
        if (!hasReferenceTests)
        {
            return antCriteriaResults;
        }

        // Validate the contract before we materialize anything. The sandbox-
        // leak invariant in ContractValidator (phase 1) catches a reference
        // source that resolves inside workingDir.
        var violations = ContractValidator.Validate(contract, _capabilities);
        if (violations.Count > 0)
        {
            // Fail every reference-test criterion; preserve other criteria.
            return RewriteFailingReferenceTests(contract, antCriteriaResults, string.Join("; ", violations));
        }

        var workingDir = contract.Environment.WorkingDir;
        var updated = new List<CriterionResult>(antCriteriaResults.Count);
        var byId = antCriteriaResults.ToDictionary(c => c.CriterionId, StringComparer.Ordinal);
        var start = await RunStartRecordsAsync(contract.RunId, ct).ConfigureAwait(false);

        foreach (var criterion in contract.SuccessCriteria)
        {
            if (criterion.Check is not ReferenceTestsCheck rt)
            {
                if (byId.TryGetValue(criterion.Id, out var existing))
                {
                    updated.Add(existing);
                }
                continue;
            }

            var verdict = _policy.Evaluate(rt.Source, rt.Command, workingDir);
            if (!verdict.IsAllowed)
            {
                _logger.LogWarning(
                    "Reference tests refused for run {RunId}, criterion {CriterionId}: {Reason}",
                    contract.RunId, LogText.Escape(criterion.Id), LogText.Escape(verdict.Refusal));
                updated.Add(new CriterionResult(criterion.Id, CriterionStatus.Fail));
                continue;
            }

            var (pass, reason) = await RunOneReferenceCriterion(workingDir, verdict.Invocation, rt.Expected, start, ct).ConfigureAwait(false);
            updated.Add(new CriterionResult(
                criterion.Id,
                pass ? CriterionStatus.Pass : CriterionStatus.Fail,
                reason));
        }

        return updated;
    }

    private static IReadOnlyList<CriterionResult> RewriteFailingReferenceTests(
        ExecutionContract contract,
        IReadOnlyList<CriterionResult> antCriteriaResults,
        string _violationMessage)
    {
        var byId = antCriteriaResults.ToDictionary(c => c.CriterionId, StringComparer.Ordinal);
        var updated = new List<CriterionResult>(antCriteriaResults.Count);
        foreach (var criterion in contract.SuccessCriteria)
        {
            if (criterion.Check is ReferenceTestsCheck)
            {
                updated.Add(new CriterionResult(criterion.Id, CriterionStatus.Fail));
            }
            else if (byId.TryGetValue(criterion.Id, out var existing))
            {
                updated.Add(existing);
            }
        }
        return updated;
    }

    private async Task<(bool Pass, string Reason)> RunOneReferenceCriterion(
        string workingDir,
        ReferenceTestsInvocation invocation,
        int expected,
        RunStartRecords start,
        CancellationToken ct)
    {
        if (!Directory.Exists(invocation.Source))
        {
            return (false, null);
        }

        // AB#863: before the mirror, so only the agent's edits are compared.
        if (ProjectShapeShortfall(start.Projects, start.Failure, workingDir) is { } shapeShortfall)
        {
            return Failed(workingDir, shapeShortfall);
        }

        // AB#863: the end state as the agent left it, before the mirror overwrites tests/; the
        // run-start copy puts back from the compensation log only what differs from it.
        var endState = FileBaseline.Capture(workingDir, _ => true);

        var testsDir = Path.Combine(workingDir, "tests");
        var mirrored = new List<string>();
        if (!MirrorDirectory(invocation.Source, testsDir, workingDir, mirrored))
        {
            _logger.LogWarning(
                "Reference tests refused: a mirror target under {TestsDir} resolves outside the working dir.",
                LogText.Escape(testsDir));
            return (false, null);
        }

        // The policy refused whitespace, quotes and shell metacharacters in every argument, so
        // joining the tokens and splitting them again at launch gives the same arguments.
        var command = string.Join(' ', [invocation.Executable, .. invocation.Arguments]);
        var (listing, hostFailure) = await HostListingAsync(workingDir, invocation.Source, command, start, endState, ct).ConfigureAwait(false);
        if (hostFailure is not null)
        {
            return Failed(workingDir, hostFailure);
        }
        if (ListingShortfall(listing) is { } listingShortfall)
        {
            return Failed(workingDir, listingShortfall);
        }

        var run = await CriterionCommands.RunAsync(_launcher, command, workingDir, _timeout, ct).ConfigureAwait(false);
        if (RunShortfall(listing.Tests, run, expected) is { } runShortfall)
        {
            return Failed(workingDir, runShortfall);
        }

        // AB#868: the reference tests' Assert must still fail: a src file can shadow it as well.
        // The mirrored files are the host's, so a test attribute they declare is trusted.
        var canary = await AssertionCanary.RunAsync(_launcher, command, workingDir, mirrored.Count == 0 ? null : string.Join(",", mirrored), _timeout, ct).ConfigureAwait(false);
        if (canary.Outcome == CanaryOutcome.NotHeld)
        {
            return Failed(workingDir, canary.Reason);
        }

        return (true, null);
    }

    private (bool Pass, string Reason) Failed(string workingDir, string reason)
    {
        _logger.LogWarning("Reference tests failed in {WorkingDir}: {Reason}", LogText.Escape(workingDir), LogText.Escape(reason));
        return (false, reason);
    }

    // AB#863: null when no project file changed which tests are built or run since run start.
    // Strict, as for a RequireBaselineTests check without a run-start listing: the hidden suite
    // was never listed, so only an added PackageReference / ProjectReference is allowed. With
    // no project file at run start, a project file now cannot be compared, so it fails.
    internal static string ProjectShapeShortfall(IReadOnlyList<ProjectShape> startProjects, string startFailure, string workingDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        if (startProjects is null)
        {
            return "the project files cannot be checked against the start of the run: " + (startFailure ?? "no run-start capture");
        }

        if (startProjects.Count == 0)
        {
            return ProjectShapes.Capture(workingDir).Count == 0
                ? null
                : "the project files cannot be checked against the start of the run: it recorded none";
        }

        var violations = ProjectShapes.Violations(startProjects, workingDir, strict: true);
        return violations.Count == 0
            ? null
            : "a project file changed which tests are built or run: " + string.Join("; ", violations);
    }

    // AB#863: null when the listing of the tree as mirrored named at least one test.
    internal static string ListingShortfall(KnownTestsListing listing)
    {
        if (listing is null)
        {
            return "the reference tests could not be listed";
        }

        if (!listing.Listed)
        {
            return "the reference tests could not be listed: " + (listing.Failure ?? "no reason recorded");
        }

        return listing.Tests is { Count: > 0 } ? null : "0 reference tests were discovered";
    }

    // AB#863: null when the run is positive evidence that every listed test ran and passed:
    // exit 0 as expected, a readable TRX of a run that completed, each listed test in it as run
    // and passed. Reasons give counts only: the hidden suite's test names stay out of the
    // run's results.
    internal static string RunShortfall(IReadOnlyList<string> expectedTests, CriterionRun run, int expected)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (expected != 0)
        {
            return $"a reference test check passes only when its tests pass (exit 0), but it expects exit {expected}";
        }

        var wanted = (expectedTests ?? []).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0)
        {
            return "0 reference tests were discovered";
        }

        if (run.RanTests is null)
        {
            return "the reference test run left no readable test results: " + (run.Failure ?? "no reason recorded");
        }

        if (run.ExitCode != expected)
        {
            return $"the reference test run exited {run.ExitCode}, expected {expected}";
        }

        if (run.RunAborted)
        {
            return "the reference test run did not complete";
        }

        var ran = run.RanTests.ToHashSet(StringComparer.Ordinal);
        var notRun = wanted.Count(t => !ran.Contains(t));
        if (notRun > 0)
        {
            return $"{notRun} of {wanted.Count} reference tests did not run";
        }

        var passed = (run.PassedTests ?? []).ToHashSet(StringComparer.Ordinal);
        var notPassed = wanted.Count(t => !passed.Contains(t));
        if (notPassed > 0)
        {
            return $"{notPassed} of {wanted.Count} reference tests did not pass";
        }

        return run.Failure;
    }

    // AB#863: the expected test ids, listed on a host copy of the run-start tree with the hidden
    // suite mirrored into its tests/. endState: the working dir's hashes before the mirror. The
    // files the mirror wrote are left to the mirror, so an agent edit to one needs no undoing.
    private async Task<(KnownTestsListing Listing, string Failure)> HostListingAsync(
        string workingDir,
        string source,
        string command,
        RunStartRecords start,
        FileBaseline endState,
        CancellationToken ct)
    {
        if (start.Manifest is null || start.FirstLogged is null)
        {
            return (null, "the expected tests cannot be listed: " + (start.ManifestFailure ?? "no run-start manifest"));
        }

        var manifest = FileBaseline.FromHashes(start.Manifest);
        if (manifest.IsOverEntryLimit || endState.IsOverEntryLimit)
        {
            return (null, "the expected tests cannot be listed: the folder has too many files to rebuild the code from the start of the run");
        }

        var mirroredPaths = Directory.EnumerateFiles(source, "*", MirrorEnumeration)
            .Select(f => "tests/" + Path.GetRelativePath(source, f).Replace(Path.DirectorySeparatorChar, '/'))
            .ToHashSet(LedgerDiffSnapshotter.PathKeyComparer);
        var startFiles = FileBaseline.FromHashes(start.Manifest
            .Where(e => !mirroredPaths.Contains(e.Key))
            .ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal));
        var startPaths = new HashSet<string>(startFiles.Hashes.Keys, LedgerDiffSnapshotter.PathKeyComparer);
        var (copy, copyFailure) = await RunStartTree.CopyAsync(workingDir, HostCopyPrefix, startFiles, endState, start.FirstLogged, startPaths.Contains, ct).ConfigureAwait(false);
        if (copy is null)
        {
            return (null, "the expected tests cannot be listed: " + copyFailure);
        }

        using (copy)
        {
            if (!MirrorDirectory(source, Path.Combine(copy.Tree, "tests"), copy.Tree, []))
            {
                return (null, "the expected tests cannot be listed: the hidden tests could not be copied into the code from the start of the run");
            }

            var listing = await _lister.ListAsync(AssertionCanary.WithoutBuildSwitches(command), copy.Tree, _timeout, ct).ConfigureAwait(false);
            return (listing, null);
        }
    }

    // The run's step-0 records the grading compares against, or why each is missing.
    private sealed record RunStartRecords(
        IReadOnlyList<ProjectShape> Projects,
        string Failure,
        IReadOnlyDictionary<string, string> Manifest,
        IReadOnlyDictionary<string, CompensationEntry> FirstLogged,
        string ManifestFailure);

    private async Task<RunStartRecords> RunStartRecordsAsync(Ulid runId, CancellationToken ct)
    {
        if (_runStore is null)
        {
            const string NoJournal = "the run journal is not available";
            return new RunStartRecords(null, NoJournal, null, null, NoJournal);
        }

        IReadOnlyList<ActivityJournalEntry> journal;
        try
        {
            journal = await _runStore.ReadJournalAsync(runId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JournalVerificationException or JsonException or IOException or UnauthorizedAccessException)
        {
            var unreadable = "the run-start capture could not be read: " + ex.Message;
            return new RunStartRecords(null, unreadable, null, null, unreadable);
        }

        IReadOnlyList<ProjectShape> projects;
        string projectsFailure = null;
        try
        {
            projects = JournaledRunStartBaseline.RunStartProjectsOf(journal);
            projectsFailure = projects is null ? "the run has no run-start capture of its project files" : null;
        }
        catch (JsonException ex)
        {
            projects = null;
            projectsFailure = "the run-start capture could not be read: " + ex.Message;
        }

        try
        {
            var manifest = RunStartTree.ManifestOf(journal);
            if (manifest is null)
            {
                return new RunStartRecords(projects, projectsFailure, null, null, "the run did not record its files when it started");
            }

            var firstLogged = await RunStartTree.FirstLoggedAsync(_runStore, runId, ct).ConfigureAwait(false);
            return new RunStartRecords(projects, projectsFailure, manifest, firstLogged, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new RunStartRecords(projects, projectsFailure, null, null, "the run's records from its start could not be read: " + ex.Message);
        }
    }

    // Recursive copy — preserves directory structure. Files in dst with
    // matching paths get overwritten (the agent's authored tests are
    // expected to be overwritten by the reference set, by design).
    // Symlinks / junctions in the source are skipped, not followed, so a link
    // inside a holdout root cannot pull in a directory outside it. False (and
    // nothing more is copied) when a target directory resolves outside the
    // working dir, e.g. a tests/ junction shipped by the repo, or a target file
    // is itself a link that the copy would write through.
    private static bool MirrorDirectory(string src, string dst, string workingDir, List<string> mirrored)
    {
        var realWorkingDir = WorkingDirPolicy.RealPathOf(workingDir);
        if (realWorkingDir is null || !IsInside(dst, realWorkingDir))
        {
            return false;
        }

        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src, "*", MirrorEnumeration))
        {
            var rel = Path.GetRelativePath(src, file);
            var target = Path.Combine(dst, rel);
            var targetDir = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(targetDir) || !IsInside(targetDir, realWorkingDir))
            {
                return false;
            }

            Directory.CreateDirectory(targetDir);
            if (File.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            File.Copy(file, target, overwrite: true);
            mirrored.Add(Path.GetRelativePath(workingDir, target).Replace(Path.DirectorySeparatorChar, '/'));
        }

        return true;
    }

    private static bool IsInside(string path, string realWorkingDir)
        => WorkingDirPolicy.RealPathOf(path) is { } realPath && WorkingDirPolicy.IsSameOrUnder(realPath, realWorkingDir);
}
