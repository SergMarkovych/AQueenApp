using System.Text.RegularExpressions;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// AB#843: what one criterion command did: its exit code, and whether a test-run summary
// reported at least one passed test.
internal sealed record CriterionRun(int ExitCode, bool AnyTestPassed);

// AB#843: grades the ExitCodeCheck criteria of one working-tree state by running each
// criterion's own command, never by another command's exit code.
//   - The loop already ran the contract's test command for this state, so a criterion on
//     the plain test command is graded from that exit code (unknown fails), as before.
//     Plain means the contract's test command or a run_tests bound command itself, with
//     nothing added (in a planned contract both are `dotnet test`).
//   - Any other command must pass the compiler's run_tests allowlist
//     (TriviallyTrueCriteria.WithinRunTestsBound); outside it the criterion fails and
//     nothing is started.
//   - A filtered run passes only when a test passed: VSTest exits 0 when the filter
//     matches no test.
//   - Each distinct command (whitespace-normalized) runs once per instance, one at a
//     time: runs in one working tree share bin/obj.
// One instance per tree state; not thread-safe.
internal sealed class CriterionCommands
{
    // VSTest's per-project summary, e.g. "Passed!  - Failed:     0, Passed:     1, Skipped: ...".
    private static readonly Regex RunSummary = new(
        @"^[ \t]*(?:Passed|Failed|Skipped)![ \t]+-[ \t]+Failed:[ \t]*\d+,[ \t]*Passed:[ \t]*(?<passed>\d+),",
        RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.ExplicitCapture);

    private readonly HashSet<string> _plainTestCommands;
    private readonly int? _testExitCode;
    private readonly IReadOnlyList<string> _runTestsCommands;
    private readonly Func<string, CancellationToken, Task<CriterionRun>> _run;
    private readonly Dictionary<string, CriterionRun> _runs = new(StringComparer.Ordinal);

    private CriterionCommands(
        string testCommand,
        int? testExitCode,
        IReadOnlyList<string> runTestsCommands,
        Func<string, CancellationToken, Task<CriterionRun>> run)
    {
        _plainTestCommands = runTestsCommands
            .Append(testCommand)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(TestBaseline.NormalizeCommand)
            .ToHashSet(StringComparer.Ordinal);
        _testExitCode = testExitCode;
        _runTestsCommands = runTestsCommands;
        _run = run;
    }

    // testExitCode: the exit code of the loop's own run of the contract's test command in
    // this tree state, null when unknown. run: how a criterion command is executed; by
    // default ProcessRunner in the contract's working dir.
    public static CriterionCommands For(
        ExecutionContract contract,
        int? testExitCode,
        Func<string, CancellationToken, Task<CriterionRun>> run = null)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var workingDir = contract.Environment.WorkingDir;
        return new CriterionCommands(
            contract.Environment.TestCommand,
            testExitCode,
            TriviallyTrueCriteria.RunTestsCommands(contract),
            run ?? ((command, ct) => RunAsync(command, workingDir, ct)));
    }

    public async Task<bool> PassesAsync(ExitCodeCheck check, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (string.IsNullOrWhiteSpace(check.Command))
        {
            return false;
        }

        var command = TestBaseline.NormalizeCommand(check.Command);
        if (_plainTestCommands.Contains(command))
        {
            return _testExitCode.HasValue && _testExitCode.Value == check.Expected;
        }

        if (!TriviallyTrueCriteria.WithinRunTestsBound(check, _runTestsCommands))
        {
            return false;
        }

        if (!_runs.TryGetValue(command, out var run))
        {
            run = await _run(check.Command.Trim(), ct).ConfigureAwait(false);
            _runs[command] = run;
        }

        return run.ExitCode == check.Expected && (run.AnyTestPassed || !TriviallyTrueCriteria.HasFilter(check));
    }

    // Spawns the command (no shell, host secrets scrubbed: ProcessRunner) in workingDir.
    public static async Task<CriterionRun> RunAsync(string command, string workingDir, CancellationToken ct)
    {
        var outcome = await ProcessRunner.RunAsync(command, workingDir, ct).ConfigureAwait(false);
        return new CriterionRun(outcome.ExitCode, AnyTestPassed(outcome.Stdout));
    }

    internal static bool AnyTestPassed(string output)
        => !string.IsNullOrEmpty(output)
            && RunSummary.Matches(output).Any(m => m.Groups["passed"].Value.Any(digit => digit != '0'));
}
