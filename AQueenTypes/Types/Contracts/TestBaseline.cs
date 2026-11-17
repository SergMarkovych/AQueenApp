using System.Text.RegularExpressions;

namespace AQueen.Types.Contracts;

public enum BaselineVerdict
{
    Unknown,
    Green,
    Red,
}

public sealed class TestBaseline
{
    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.CultureInvariant);

    private readonly Dictionary<string, int> _exitCodes;
    private readonly HashSet<string> _passedTests;
    private readonly HashSet<string> _failedTests;

    private TestBaseline(Dictionary<string, int> exitCodes, HashSet<string> passedTests = null, HashSet<string> failedTests = null)
    {
        _exitCodes = exitCodes;
        _passedTests = passedTests;
        _failedTests = failedTests;
    }

    public static TestBaseline NotCaptured { get; } = new(null);

    public bool IsCaptured => _exitCodes is not null;

    // AB#766: true when the run-start TRX outcomes of single tests are known (TestVerdict).
    public bool HasTestOutcomes => _passedTests is not null;

    public static TestBaseline FromExitCodes(IReadOnlyDictionary<string, int> exitCodeByCommand)
        => FromRun(exitCodeByCommand, null, null);

    // AB#766: exit codes plus the run-start TRX outcome of each test (passed / failed names, as
    // the TRX test name and Class.Method). Null lists: the outcomes are not known.
    public static TestBaseline FromRun(IReadOnlyDictionary<string, int> exitCodeByCommand, IEnumerable<string> passedTests, IEnumerable<string> failedTests)
    {
        ArgumentNullException.ThrowIfNull(exitCodeByCommand);
        // Case-insensitive, as the run_tests bound compares commands (TriviallyTrueCriteria).
        var exitCodes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (command, exitCode) in exitCodeByCommand)
        {
            if (!string.IsNullOrWhiteSpace(command))
            {
                exitCodes[NormalizeCommand(command)] = exitCode;
            }
        }
        return passedTests is null || failedTests is null
            ? new TestBaseline(exitCodes)
            : new TestBaseline(exitCodes, new HashSet<string>(passedTests, StringComparer.Ordinal), new HashSet<string>(failedTests, StringComparer.Ordinal));
    }

    public BaselineVerdict Verdict(CheckSpec check)
    {
        if (!IsCaptured)
        {
            return BaselineVerdict.Unknown;
        }
        return check switch
        {
            ExitCodeCheck e when !string.IsNullOrWhiteSpace(e.Command) && _exitCodes.TryGetValue(NormalizeCommand(e.Command), out var code)
                => code == e.Expected ? BaselineVerdict.Green : BaselineVerdict.Red,
            FileUnchangedCheck f when !string.IsNullOrWhiteSpace(f.Glob) => BaselineVerdict.Green,
            ExistingFilesUnchangedCheck x when !string.IsNullOrWhiteSpace(x.Glob) => BaselineVerdict.Green,
            _ => BaselineVerdict.Unknown,
        };
    }

    // AB#766: a single test at run start: Red when it failed, Green when it passed, Unknown when
    // it was skipped, not run, or the outcomes are not known.
    public BaselineVerdict TestVerdict(string test)
    {
        if (!HasTestOutcomes || string.IsNullOrWhiteSpace(test))
        {
            return BaselineVerdict.Unknown;
        }
        if (_failedTests.Contains(test))
        {
            return BaselineVerdict.Red;
        }
        return _passedTests.Contains(test) ? BaselineVerdict.Green : BaselineVerdict.Unknown;
    }

    // AB#913: how many tests failed at run start (Red by TestVerdict); 0 when the outcomes are not known.
    public int RedTestCount => HasTestOutcomes ? _failedTests.Count : 0;

    public static string NormalizeCommand(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return WhitespaceRun.Replace(command.Trim(), " ");
    }
}
