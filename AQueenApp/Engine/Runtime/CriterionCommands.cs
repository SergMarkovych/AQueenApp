using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// AB#843: what one criterion command did. TestsPassed: the run's TRX shows a passed test,
// and, for a filter on test names, a passed test the filter names. Failure: why the run
// cannot pass (timed out, no TRX, refused), null otherwise.
internal sealed record CriterionRun(int ExitCode, bool TestsPassed, string Failure);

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
//     VSTest exits 0 when a filter matches nothing.
//   - Each distinct command (whitespace-normalized) runs once per instance, one at a
//     time: runs in one working tree share bin/obj.
// One instance per tree state; not thread-safe.
internal sealed class CriterionCommands
{
    private const string TrxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    // Options that would move, replace or feed the host's TRX logger: loggers, results
    // directory, run settings, test adapters, and any VSTest* MSBuild property.
    private static readonly Regex HostOwnedOption = new(
        @"(?<![\w-])(?:--logger|-l|--results-directory|--settings|-s|--test-adapter-path|-a)(?![\w-])"
            + @"|(?<![\w-])(?:/|-{1,2})(?:p|property):VSTest\w*\s*=",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly XmlReaderSettings TrxReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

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

    public static TimeSpan DefaultRunTimeout { get; } = new ContractBudgetOptions().CriterionRunTimeout;

    // testExitCode: the exit code of the loop's own run of the contract's test command in
    // this tree state, null when unknown. run: how a criterion command is executed; by
    // default RunAsync in the contract's working dir, bounded by DefaultRunTimeout.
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
            run ?? ((command, ct) => RunAsync(command, workingDir, DefaultRunTimeout, ct)));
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

        return run.Failure is null && run.TestsPassed && run.ExitCode == check.Expected;
    }

    // Runs the command (no shell, host secrets scrubbed, process tree killed on timeout or
    // cancellation: ProcessRunner) with a TRX logger the host appends, writing into a fresh
    // temp directory outside workingDir that is deleted afterwards.
    public static async Task<CriterionRun> RunAsync(string command, string workingDir, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (HostOwnedOption.IsMatch(command))
        {
            return new CriterionRun(-1, false, "the command sets its own logger, results directory or settings");
        }
        if (timeout <= TimeSpan.Zero)
        {
            return new CriterionRun(-1, false, "timed out: no run time left");
        }

        var resultsDir = Path.Combine(Path.GetTempPath(), "aqueen-criterion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(resultsDir);
        try
        {
            var realResults = WorkingDirPolicy.RealPathOf(resultsDir);
            var realWorkingDir = WorkingDirPolicy.RealPathOf(workingDir);
            if (realResults is null || realWorkingDir is null || WorkingDirPolicy.IsSameOrUnder(realResults, realWorkingDir))
            {
                return new CriterionRun(-1, false, "the results directory is not outside the working dir");
            }

            // A prefix, not a file name: each test project writes its own TRX
            // (<prefix>_<tfm>_<timestamp>.trx) instead of overwriting one shared file.
            var trxPrefix = Guid.NewGuid().ToString("N");
            var bounded = $"{command.Trim()} --logger \"trx;LogFilePrefix={trxPrefix}\" --results-directory \"{resultsDir}\"";
            var outcome = await ProcessRunner.RunAsync(bounded, workingDir, timeout, ct).ConfigureAwait(false);
            if (outcome.TimedOut)
            {
                return new CriterionRun(-1, false, $"timed out after {timeout}");
            }

            var (passed, failure) = GradeTrx(Directory.GetFiles(resultsDir, trxPrefix + "*.trx"), command);
            return new CriterionRun(outcome.ExitCode, passed, failure);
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
        ArgumentNullException.ThrowIfNull(trxPaths);
        if (trxPaths.Count == 0)
        {
            return (false, "no TRX was written");
        }

        var passed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trxPath in trxPaths)
        {
            if (!File.Exists(trxPath))
            {
                return (false, "no TRX was written");
            }

            XDocument trx;
            try
            {
                using var reader = XmlReader.Create(trxPath, TrxReaderSettings);
                trx = XDocument.Load(reader);
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                return (false, "a TRX is unreadable: " + ex.Message);
            }

            passed.UnionWith(PassedTestNames(trx));
        }

        if (passed.Count == 0)
        {
            return (false, "no test passed");
        }

        return TriviallyTrueCriteria.Filter(new ExitCodeCheck(command, 0), passed).Verdict == FilterVerdict.MatchesNothing
            ? (false, "no passed test matches the filter")
            : (true, null);
    }

    private static IEnumerable<string> PassedTestNames(XDocument trx)
    {
        XNamespace ns = TrxNamespace;
        var methodNames = trx.Descendants(ns + "UnitTest")
            .Where(t => t.Attribute("id") is not null)
            .GroupBy(t => (string)t.Attribute("id"), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => QualifiedName(g.First(), ns), StringComparer.OrdinalIgnoreCase);
        return trx.Descendants(ns + "UnitTestResult")
            .Where(r => string.Equals((string)r.Attribute("outcome"), "Passed", StringComparison.Ordinal))
            .SelectMany(r => new[]
            {
                (string)r.Attribute("testName"),
                (string)r.Attribute("testId") is { } id && methodNames.TryGetValue(id, out var name) ? name : null,
            })
            .Where(n => !string.IsNullOrWhiteSpace(n));
    }

    private static string QualifiedName(XElement unitTest, XNamespace ns)
        => unitTest.Element(ns + "TestMethod") is { } method
            && (string)method.Attribute("className") is { Length: > 0 } className
            && (string)method.Attribute("name") is { Length: > 0 } methodName
                ? className + "." + methodName
                : (string)unitTest.Attribute("name");
}
