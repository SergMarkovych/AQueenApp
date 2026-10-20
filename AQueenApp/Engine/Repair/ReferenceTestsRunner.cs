using System.Diagnostics;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Repair;

// Production IReferenceTestsRunner. For each SuccessCriterion with a
// ReferenceTestsCheck, this runner:
//   1. Validates the contract (sandbox-leak invariant from phase 1).
//   2. Mirrors the contents of `Source/tests/` into
//      `<workingDir>/tests/` (overwriting agent-authored tests).
//   3. Spawns the configured `Command` with `<workingDir>` as cwd.
//   4. Compares the exit code to `Expected`; writes Pass / Fail into
//      the criterion-result for that criterion.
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
public sealed class ReferenceTestsRunner(IOptions<ContractCompilerOptions> compilerOptions) : IReferenceTestsRunner
{
    private readonly IReadOnlyDictionary<ActionKind, ActionCapability> _capabilities =
        (compilerOptions ?? throw new ArgumentNullException(nameof(compilerOptions))).Value.RequireActionCapabilities();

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

            var pass = await RunOneReferenceCriterion(workingDir, rt, ct).ConfigureAwait(false);
            updated.Add(new CriterionResult(
                criterion.Id,
                pass ? CriterionStatus.Pass : CriterionStatus.Fail));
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

    private static async Task<bool> RunOneReferenceCriterion(
        string workingDir,
        ReferenceTestsCheck rt,
        CancellationToken ct)
    {
        if (!Directory.Exists(rt.Source))
        {
            return false;
        }

        var testsDir = Path.Combine(workingDir, "tests");
        Directory.CreateDirectory(testsDir);
        MirrorDirectory(rt.Source, testsDir);

        // Parse Command into executable + args. Naive whitespace split is fine
        // for the v1 contract — `dotnet test` is the canonical command.
        var parts = rt.Command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var psi = new ProcessStartInfo
        {
            FileName = parts[0],
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        for (var i = 1; i < parts.Length; i++)
        {
            psi.ArgumentList.Add(parts[i]);
        }

        using var proc = Process.Start(psi);
        if (proc is null) { return false; }

        // Drain stdout/stderr IN PARALLEL with the wait. RedirectStandardOutput
        // (set above) fills the OS pipe buffer (~4 KB on Windows) and deadlocks
        // WaitForExit if the parent never reads. `dotnet test` output routinely
        // exceeds 4 KB. See:
        // https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.process.standardoutput#remarks
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            await stdoutTask.ConfigureAwait(false);
            await stderrTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }

        return proc.ExitCode == rt.Expected;
    }

    // Recursive copy — preserves directory structure. Files in dst with
    // matching paths get overwritten (the agent's authored tests are
    // expected to be overwritten by the reference set, by design).
    private static void MirrorDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file);
            var target = Path.Combine(dst, rel);
            var targetDir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }
            File.Copy(file, target, overwrite: true);
        }
    }
}
