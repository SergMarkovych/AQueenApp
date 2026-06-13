namespace AQueen.App.Engine.Ants.Ide;

// Shared line-ending + trailing-newline handling for the file-mutation handlers
// (edit_file, replace_in_file). LLMs reliably mangle two formatting things:
//   - line endings (LF vs CRLF vs CR) — many models normalize to LF
//   - trailing newlines at EOF — many models trim them
// Matching is done in LF-space (Canonicalize / NormalizeLineEndings) so this
// drift never causes a false mismatch; the write re-applies the file's ORIGINAL
// convention and trailing-newline presence. Extracted from EditFileHandler so
// both handlers share one implementation.
internal static class FileEditing
{
    internal enum LineEndingConvention { Lf, Crlf, Cr }

    internal static LineEndingConvention DetectLineEndingConvention(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                return i + 1 < text.Length && text[i + 1] == '\n'
                    ? LineEndingConvention.Crlf
                    : LineEndingConvention.Cr;
            }

            if (text[i] == '\n')
            {
                return LineEndingConvention.Lf;
            }
        }
        return LineEndingConvention.Lf;
    }

    internal static string Canonicalize(string text)
        => StripTrailingNewlines(NormalizeLineEndings(text));

    internal static string NormalizeLineEndings(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    internal static string StripTrailingNewlines(string text)
    {
        var end = text.Length;
        while (end > 0 && (text[end - 1] == '\n' || text[end - 1] == '\r'))
        {
            end--;
        }
        return text[..end];
    }

    internal static bool HasTrailingNewline(string text)
        => text.Length > 0 && (text[^1] == '\n' || text[^1] == '\r');

    internal static string ApplyLineEndingConvention(string text, LineEndingConvention convention)
    {
        var lf = NormalizeLineEndings(text);
        return convention switch
        {
            LineEndingConvention.Crlf => lf.Replace("\n", "\r\n", StringComparison.Ordinal),
            LineEndingConvention.Cr => lf.Replace('\n', '\r'),
            _ => lf,
        };
    }

    internal static string LineEnding(LineEndingConvention convention) => convention switch
    {
        LineEndingConvention.Crlf => "\r\n",
        LineEndingConvention.Cr => "\r",
        _ => "\n",
    };
}
