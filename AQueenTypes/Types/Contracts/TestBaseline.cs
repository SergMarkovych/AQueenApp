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

    private TestBaseline(Dictionary<string, int> exitCodes) => _exitCodes = exitCodes;

    public static TestBaseline NotCaptured { get; } = new(null);

    public bool IsCaptured => _exitCodes is not null;

    public static TestBaseline FromExitCodes(IReadOnlyDictionary<string, int> exitCodeByCommand)
    {
        ArgumentNullException.ThrowIfNull(exitCodeByCommand);
        var exitCodes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (command, exitCode) in exitCodeByCommand)
        {
            if (!string.IsNullOrWhiteSpace(command))
            {
                exitCodes[NormalizeCommand(command)] = exitCode;
            }
        }
        return new TestBaseline(exitCodes);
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
            _ => BaselineVerdict.Unknown,
        };
    }

    public static string NormalizeCommand(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return WhitespaceRun.Replace(command.Trim(), " ");
    }
}
