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
        new(@"(?<![\w.\\/])(?:[\w.-]+[\\/])*\.\.[\\/]" + PathChars + "*", RegexOptions.CultureInvariant),
    ];

    private static readonly Regex PosixToken = new(@"(?<![\w:/.~\\])/[A-Za-z0-9._-]+/" + PathChars + "*", RegexOptions.CultureInvariant);

    private static readonly Regex OsRootToken = new(
        @"(?<![\w:/.~\\])/(?:Windows|Program Files \(x86\)|Program Files|ProgramData|Users)/" + PathChars + "*",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly string SystemDriveRoot = SystemRoot();

    private static readonly char[] TrailingPunctuation = ['.', ',', ';', ':', '!', '?', ')', ']', '}', '\'', '"'];

    public static IReadOnlyList<string> Collisions(
        string intent,
        string workingDir,
        IReadOnlyList<CompileScope> foreignScopes,
        IReadOnlyCollection<string> absolutePathRoots)
        => Collisions(intent, workingDir, foreignScopes, absolutePathRoots, plain: false);

    // AB#912: plain asks the owner's product question (OwnerQuestions) instead of the ADR-0022 wording.
    public static IReadOnlyList<string> Collisions(
        string intent,
        string workingDir,
        IReadOnlyList<CompileScope> foreignScopes,
        IReadOnlyCollection<string> absolutePathRoots,
        bool plain)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(workingDir);
        var text = PhraseLexicon.Normalize(intent, formAsSpace: true);
        var original = Visible(intent);
        var questions = new List<string>();
        var root = Path.GetFullPath(workingDir);

        var posix = PosixToken.Matches(original)
            .Where(m => !IsRouteTemplate(original, m))
            .Select(m => m.Value.TrimEnd(TrailingPunctuation))
            .Where(t => IsFileSystemPath(t, root, absolutePathRoots ?? []));
        var osRoots = OsRootToken.Matches(original)
            .Where(m => !IsRouteTemplate(original, m))
            .Select(m => m.Value.TrimEnd(TrailingPunctuation));
        var tokens = PathTokens.SelectMany(p => p.Matches(original)).Select(m => m.Value.TrimEnd(TrailingPunctuation)).Concat(posix).Concat(osRoots);
        foreach (var token in tokens.Distinct(StringComparer.Ordinal))
        {
            if (token.Length > 0 && !ResolvesInside(token, root))
            {
                questions.Add(plain ? OwnerQuestions.OutsideFolder(token) : $"The intent refers to '{token}', which resolves outside this run's working dir. Which project should this run change?");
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
                questions.Add(plain ? OwnerQuestions.OtherProject(hit, scope.Name) : $"The intent names '{hit}', which belongs to the registered project '{scope.Name}', not this run. Which project should this run change?");
            }
        }

        return questions;
    }

    private static bool IsFileSystemPath(string token, string root, IReadOnlyCollection<string> absolutePathRoots)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (absolutePathRoots.Any(r => string.Equals(token.TrimEnd('/'), r, comparison) || token.StartsWith(r + "/", comparison)))
        {
            return true;
        }
        var firstSegment = token.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrEmpty(firstSegment))
        {
            return false;
        }
        var workingDriveRoot = Path.GetPathRoot(root) ?? "/";
        return TopSegmentExists(workingDriveRoot, firstSegment)
            || (SystemDriveRoot.Length > 0 && !string.Equals(SystemDriveRoot, workingDriveRoot, comparison) && TopSegmentExists(SystemDriveRoot, firstSegment));
    }

    private static bool IsRouteTemplate(string text, Match match)
    {
        var end = match.Index + match.Length;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }
        var run = text.AsSpan(match.Index, end - match.Index);
        return run.Contains('{') || run.Contains("/:", StringComparison.Ordinal);
    }

    private static bool TopSegmentExists(string driveRoot, string firstSegment)
    {
        try
        {
            var top = Path.Combine(driveRoot, firstSegment);
            return Directory.Exists(top) || File.Exists(top);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string SystemRoot()
    {
        var systemDirectory = Environment.SystemDirectory;
        return string.IsNullOrEmpty(systemDirectory) ? string.Empty : Path.GetPathRoot(systemDirectory) ?? string.Empty;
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
            var anchored = OperatingSystem.IsWindows() && expanded.StartsWith('/') && !expanded.StartsWith("//", StringComparison.Ordinal)
                ? Path.Combine(Path.GetPathRoot(root) ?? string.Empty, expanded.TrimStart('/'))
                : expanded;
            var full = Path.GetFullPath(Path.IsPathRooted(anchored) ? anchored : Path.Combine(root, anchored));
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
