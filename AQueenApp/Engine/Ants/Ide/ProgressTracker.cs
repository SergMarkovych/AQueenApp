using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Ants.Ide;

/// <summary>
/// Counts consecutive non-advancing steps (spec 08 §2) for one IdeAnt run. Shadow mode:
/// it only measures; nothing reads it to stop a run.
/// <para>
/// This is the LOOSE advancing definition: an Ok edit_file/replace_in_file, an Ok run_tests
/// whose outcome (exit code + summary counts) differs from the previous run_tests, and an Ok
/// read_file/list_files of a path not yet read/listed this run. Re-reads, re-lists, an
/// unchanged run_tests and any Error are non-advancing; ask_owner is not counted at all.
/// The strict reading (only writes advance) is unusable as a limit: every successful run
/// opens with several exploration steps, so it would abort all of them.
/// </para>
/// </summary>
internal sealed partial class ProgressTracker
{
    private readonly HashSet<string> _observedPaths = new(StringComparer.Ordinal);
    private bool _hasTestOutcome;
    private string? _lastTestOutcome;

    public int CurrentStreak { get; private set; }

    public int MaxStreak { get; private set; }

    public void Observe(ActionKind kind, string? path, ActionResultStatus status, string? testOutcome)
    {
        if (kind == ActionKind.AskOwner)
        {
            return;
        }

        var advancing = status == ActionResultStatus.Ok && kind switch
        {
            ActionKind.EditFile or ActionKind.ReplaceInFile => true,
            ActionKind.ReadFile or ActionKind.ListFiles => _observedPaths.Add(kind + ":" + NormalizePath(path)),
            ActionKind.RunTests => IsNewTestOutcome(testOutcome),
            _ => false,
        };

        if (advancing)
        {
            CurrentStreak = 0;
            return;
        }

        CurrentStreak++;
        if (CurrentStreak > MaxStreak)
        {
            MaxStreak = CurrentStreak;
        }
    }

    // Wall-clock noise (durations, timestamps) in the raw output would make every
    // run_tests look different, so only the exit code and the summary counts are kept.
    public static string? DescribeTestOutcome(JsonElement runTestsOutput)
    {
        if (runTestsOutput.ValueKind != JsonValueKind.Object
            || !runTestsOutput.TryGetProperty("exitCode", out var exitCode)
            || exitCode.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        var sb = new StringBuilder("exit=").Append(exitCode.GetRawText());
        if (runTestsOutput.TryGetProperty("stdout", out var stdout) && stdout.ValueKind == JsonValueKind.String)
        {
            foreach (Match match in SummaryCountRegex().Matches(stdout.GetString() ?? string.Empty))
            {
                sb.Append(';')
                  .Append(match.Groups["name"].Value.ToLowerInvariant())
                  .Append('=')
                  .Append(match.Groups["count"].Value);
            }
        }
        return sb.ToString();
    }

    private bool IsNewTestOutcome(string? testOutcome)
    {
        if (_hasTestOutcome && string.Equals(_lastTestOutcome, testOutcome, StringComparison.Ordinal))
        {
            return false;
        }
        _hasTestOutcome = true;
        _lastTestOutcome = testOutcome;
        return true;
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return ".";
        }

        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        normalized = normalized.TrimEnd('/');
        return normalized.Length == 0 ? "." : normalized;
    }

    [GeneratedRegex(@"\b(?<name>total|failed|passed|succeeded|skipped)\s*:\s*(?<count>\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SummaryCountRegex();
}
