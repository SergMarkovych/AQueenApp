using AQueen.App.Business.Run;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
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
//   3. Mirrors the contents of `Source` into `<workingDir>/tests/`
//      (overwriting agent-authored tests), skipping symlinks / junctions and
//      refusing any target that resolves outside the working dir.
//   4. Runs the allowed command through the process launcher (no shell, host
//      secrets removed from the child environment by ChildEnvironment, the whole
//      process tree in a kill-on-close job, AB#845) with `<workingDir>` as cwd,
//      bounded by the criterion-run cap (ContractBudgets:CriterionRunTimeoutMinutes);
//      a run that hits it fails the criterion.
//   5. Compares the exit code to `Expected`; writes Pass / Fail into
//      the criterion-result for that criterion.
//   6. AB#868: on the expected exit code, runs the assertion canary (AssertionCanary)
//      on a copy of the tree; a canary that does not hold fails the criterion.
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
    IProcessLauncher launcher = null) : IReferenceTestsRunner
{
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

            var (pass, reason) = await RunOneReferenceCriterion(workingDir, verdict.Invocation, rt.Expected, ct).ConfigureAwait(false);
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
        CancellationToken ct)
    {
        if (!Directory.Exists(invocation.Source))
        {
            return (false, null);
        }

        var testsDir = Path.Combine(workingDir, "tests");
        var mirrored = new List<string>();
        if (!MirrorDirectory(invocation.Source, testsDir, workingDir, mirrored))
        {
            _logger.LogWarning(
                "Reference tests refused: a mirror target under {TestsDir} resolves outside the working dir.",
                LogText.Escape(testsDir));
            return (false, null);
        }

        var outcome = await _launcher.RunAsync(CreateLaunch(workingDir, invocation, _timeout), ct).ConfigureAwait(false);
        if (outcome.TimedOut)
        {
            _logger.LogWarning("Reference tests timed out after {Timeout} in {WorkingDir}.", _timeout, LogText.Escape(workingDir));
            return (false, null);
        }

        if (outcome.ExitCode != expected)
        {
            return (false, null);
        }

        // AB#868: the reference tests' Assert must still fail: a src file can shadow it as well.
        // The mirrored files are the host's, so a test attribute they declare is trusted.
        var canary = await AssertionCanary.RunAsync(_launcher, string.Join(' ', [invocation.Executable, .. invocation.Arguments]), workingDir, mirrored.Count == 0 ? null : string.Join(",", mirrored), _timeout, ct).ConfigureAwait(false);
        if (canary.Outcome == CanaryOutcome.NotHeld)
        {
            _logger.LogWarning("Reference tests failed in {WorkingDir}: {Reason}", LogText.Escape(workingDir), LogText.Escape(canary.Reason));
            return (false, canary.Reason);
        }

        return (true, null);
    }

    // The policy split the command on whitespace and allowlisted the executable +
    // verb; arguments go through ArgumentList, never a shell. The child runs the
    // repo's build and tests, so host secrets are scrubbed (the launcher's default
    // ChildEnvironment withholding).
    internal static ProcessLaunch CreateLaunch(string workingDir, ReferenceTestsInvocation invocation, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return new ProcessLaunch
        {
            FileName = invocation.Executable,
            ArgumentList = [.. invocation.Arguments],
            WorkingDirectory = workingDir,
            Timeout = timeout,
        };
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
