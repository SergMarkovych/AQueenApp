using System.Text.RegularExpressions;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Deliberation;

internal static class ScopeReferences
{
    private const string PathChars = @"[^\s'""`<>|,;()\[\]{}]";

    private static readonly Regex[] PathTokens =
    [
        new(@"(?<![\w])[A-Za-z]:[\\/]" + PathChars + "*", RegexOptions.CultureInvariant),
        new(@"(?<![\w\\])\\\\" + PathChars + "+", RegexOptions.CultureInvariant),
        new(@"(?<![\w])~[\\/]" + PathChars + "*", RegexOptions.CultureInvariant),
        new(@"(?<![\w:/.~\\])/[A-Za-z0-9._-]+/" + PathChars + "*", RegexOptions.CultureInvariant),
        new(@"(?<![\w.\\/])(?:[\w.-]+[\\/])*\.\.[\\/]" + PathChars + "*", RegexOptions.CultureInvariant),
    ];

    private static readonly char[] TrailingPunctuation = ['.', ',', ';', ':', '!', '?', ')', ']', '}', '\'', '"'];

    public static IReadOnlyList<string> Collisions(string intent, string workingDir, IReadOnlyList<CompileScope> foreignScopes)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(workingDir);
        var text = PhraseLexicon.Normalize(intent, formAsSpace: true);
        var original = Visible(intent);
        var questions = new List<string>();
        var root = Path.GetFullPath(workingDir);

        foreach (var token in PathTokens.SelectMany(p => p.Matches(original)).Select(m => m.Value.TrimEnd(TrailingPunctuation)).Distinct(StringComparer.Ordinal))
        {
            if (token.Length > 0 && !ResolvesInside(token, root))
            {
                questions.Add($"The intent refers to '{token}', which resolves outside this run's working dir. Which project should this run change?");
            }
        }

        foreach (var scope in foreignScopes ?? [])
        {
            if (scope is null)
            {
                continue;
            }
            var named = new[] { scope.Name, scope.ChannelId }.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            var hit = PhraseLexicon.Of(named).FindFirst(intent);
            if (hit is null && MentionsPath(text, scope.WorkingDir))
            {
                hit = scope.WorkingDir;
            }
            if (hit is not null)
            {
                questions.Add($"The intent names '{hit}', which belongs to the registered project '{scope.Name}', not this run. Which project should this run change?");
            }
        }

        return questions;
    }

    private static bool MentionsPath(string normalizedIntent, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        var needle = Slashes(PhraseLexicon.Normalize(path, formAsSpace: true)).TrimEnd('/');
        return needle.Length > 0 && Slashes(normalizedIntent).Contains(needle, StringComparison.Ordinal);
    }

    private static string Slashes(string text) => text.Replace('\\', '/');

    private static bool ResolvesInside(string token, string root)
    {
        var isDriveOrUnc = token.Length > 1 && (token[1] == ':' || token.StartsWith(@"\\", StringComparison.Ordinal));
        if (isDriveOrUnc && !OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            var expanded = token[0] == '~'
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), token[2..])
                : token;
            var full = Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(root, expanded));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var rootWithSeparator = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            return full.StartsWith(rootWithSeparator, comparison) || string.Equals(full, root.TrimEnd(Path.DirectorySeparatorChar), comparison);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (PathTooLongException)
        {
            return false;
        }
    }

    private static string Visible(string text)
        => new([.. text.Normalize(System.Text.NormalizationForm.FormKC).Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]);
}
