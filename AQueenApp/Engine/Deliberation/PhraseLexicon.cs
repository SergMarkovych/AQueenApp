using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AQueen.App.Engine.Deliberation;

internal sealed class PhraseLexicon
{
    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.CultureInvariant);

    private readonly List<(string Phrase, Regex Pattern)> _phrases;

    private PhraseLexicon(List<(string Phrase, Regex Pattern)> phrases) => _phrases = phrases;

    public int Count => _phrases.Count;

    public static PhraseLexicon From(IEnumerable<string> configured, IEnumerable<string> defaults)
    {
        var lexicon = new PhraseLexicon(ToPatterns(configured ?? []));
        return lexicon.Count > 0 ? lexicon : new PhraseLexicon(ToPatterns(defaults));
    }

    public static PhraseLexicon Of(IEnumerable<string> phrases) => new(ToPatterns(phrases ?? []));

    public string FindFirst(string text)
    {
        if (string.IsNullOrEmpty(text) || _phrases.Count == 0)
        {
            return null;
        }
        var spaced = Normalize(text, formAsSpace: true);
        var joined = Normalize(text, formAsSpace: false);
        var hit = _phrases.Find(p => p.Pattern.IsMatch(spaced) || p.Pattern.IsMatch(joined));
        return hit.Phrase;
    }

    public static string Normalize(string text, bool formAsSpace)
    {
        var folded = text.Normalize(NormalizationForm.FormKC);
        var visible = new StringBuilder(folded.Length);
        foreach (var rune in folded.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format)
            {
                visible.Append(rune.ToString());
            }
            else if (formAsSpace)
            {
                visible.Append(' ');
            }
        }
        return WhitespaceRun.Replace(visible.ToString().ToLowerInvariant(), " ").Trim();
    }

    private static List<(string Phrase, Regex Pattern)> ToPatterns(IEnumerable<string> phrases)
        => [.. phrases
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => (Phrase: p.Trim(), Key: Normalize(p, formAsSpace: true)))
            .Where(p => p.Key.Length > 0)
            .Select(p => (p.Phrase, new Regex(
                @"(?<![\p{L}\p{N}_])" + Regex.Escape(p.Key) + @"(?![\p{L}\p{N}_])",
                RegexOptions.CultureInvariant)))];
}
