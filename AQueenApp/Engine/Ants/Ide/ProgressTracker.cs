using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Ants.Ide;

/// <summary>
/// Counts consecutive non-advancing steps (spec 08 §2) for one IdeAnt run. Shadow mode:
/// it only measures; nothing reads it to stop a run.
/// <para>
/// Spec 08 §2 calls a step advancing when it yields "a new artifact hash not previously seen
/// in this run" or "a tool action with an effect signature (file digest change, test-count
/// change ...)". Adapted to what the ledger records, advancing is: an Ok edit_file /
/// replace_in_file whose write fingerprint (path + written content, or path + old/new
/// snippet) is new this run; an Ok run_tests whose outcome (exit code + summary counts)
/// differs from the previous run_tests; an Ok read_file / list_files of a path not yet
/// read / listed this run. Everything else is non-advancing: a repeated write (an
/// edit/revert oscillation), re-reads, re-lists, an unchanged run_tests, any Error, and
/// model turns that produced no valid tool call. ask_owner is not counted at all.
/// </para>
/// <para>
/// Exploration counts as advancing on purpose (the LOOSE definition): under the strict
/// reading where only writes advance, every successful run opens with several exploration
/// steps, so any usable limit would abort all of them.
/// </para>
/// </summary>
internal sealed partial class ProgressTracker
{
    private readonly HashSet<string> _observedPaths = new(StringComparer.Ordinal);
    private readonly HashSet<string> _observedWrites = new(StringComparer.Ordinal);
    private bool _hasTestOutcome;
    private string? _lastTestOutcome;
    private bool _unmeasured;

    public int CurrentStreak { get; private set; }

    public int MaxStreak { get; private set; }

    public int? MeasuredMaxStreak => _unmeasured ? null : MaxStreak;

    // The run ended without replaying its steps (e.g. resume straight into compensation
    // recovery), so MaxStreak does not describe it.
    public void MarkUnmeasured() => _unmeasured = true;

    public void Observe(ActionKind kind, string? path, ActionResultStatus status, string? effectFingerprint)
    {
        if (kind == ActionKind.AskOwner)
        {
            return;
        }

        var advancing = status == ActionResultStatus.Ok && kind switch
        {
            ActionKind.EditFile or ActionKind.ReplaceInFile or ActionKind.CreateFile =>
                _observedWrites.Add(kind + ":" + NormalizePath(path) + ":" + effectFingerprint),
            ActionKind.ReadFile or ActionKind.ListFiles => _observedPaths.Add(kind + ":" + NormalizePath(path)),
            ActionKind.RunTests => IsNewTestOutcome(effectFingerprint),
            _ => false,
        };

        if (advancing)
        {
            CurrentStreak = 0;
            return;
        }

        ObserveNonAdvancing();
    }

    public void ObserveNonAdvancing()
    {
        CurrentStreak++;
        if (CurrentStreak > MaxStreak)
        {
            MaxStreak = CurrentStreak;
        }
    }

    public static string? EffectFingerprint(ActionKind kind, JsonElement input, JsonElement output)
        => kind switch
        {
            ActionKind.RunTests => DescribeTestOutcome(output),
            ActionKind.EditFile or ActionKind.ReplaceInFile or ActionKind.CreateFile => DescribeWriteEffect(kind, input),
            _ => null,
        };

    // Taken from the action input, not the disk, so a replayed step yields the same value.
    public static string? DescribeWriteEffect(ActionKind kind, JsonElement input)
    {
        var written = kind switch
        {
            ActionKind.EditFile => StringProperty(input, "newContent"),
            ActionKind.CreateFile => StringProperty(input, "content"),
            ActionKind.ReplaceInFile when StringProperty(input, "oldString") is { } oldString
                && StringProperty(input, "newString") is { } newString => oldString + "\0" + newString,
            _ => null,
        };
        return written is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(written)));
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
        if (StringProperty(runTestsOutput, "stdout") is { } stdout)
        {
            foreach (Match match in SummaryCountRegex().Matches(stdout))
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

    private static string? StringProperty(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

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

    // No match timeout: a timeout depends on wall-clock time, which would make the
    // fingerprint differ between a live step and its replay. The pattern has no nested
    // quantifiers, so matching stays linear in the input.
    [GeneratedRegex(@"\b(?<name>total|failed|passed|succeeded|skipped)\s*:\s*(?<count>\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SummaryCountRegex();
}
