using System.Runtime.InteropServices;
using System.Text;

namespace AQueen.App.BackgroundTasks
{
    // AB#879: a git config file read the way git's own parser reads it (config.c), so
    // WorkingTreeFingerprint can see which paths the repo config points git at. Section and
    // key names are lowercased; a subsection keeps its case. Value is null for a bare key
    // (`[core] bare`). Includes are not followed. Anything git would reject fails the parse.
    internal static class GitConfigFile
    {
        [StructLayout(LayoutKind.Auto)]
        internal readonly record struct Entry(string Section, string Subsection, string Key, string Value);

        public static bool TryParse(string text, out IReadOnlyList<Entry> entries)
        {
            var parsed = new List<Entry>();
            entries = parsed;
            var cursor = new Cursor(text);
            string section = null;
            string subsection = null;
            var comment = false;
            for (;;)
            {
                var c = cursor.Next();
                if (c == '\n')
                {
                    if (cursor.Eof)
                    {
                        return true;
                    }

                    comment = false;
                    continue;
                }

                if (comment || IsSpace(c))
                {
                    continue;
                }

                if (c is '#' or ';')
                {
                    comment = true;
                    continue;
                }

                if (c == '[')
                {
                    if (!TryParseSection(cursor, out section, out subsection))
                    {
                        return false;
                    }

                    continue;
                }

                if (!char.IsAsciiLetter(c) || section is null || !TryParseKeyValue(cursor, c, out var key, out var value))
                {
                    return false;
                }

                parsed.Add(new Entry(section, subsection, key, value));
            }
        }

        // `[name]`, the deprecated `[name.sub]`, or `[name "sub"]` with \-escapes in the sub.
        private static bool TryParseSection(Cursor cursor, out string section, out string subsection)
        {
            section = null;
            subsection = null;
            var name = new StringBuilder();
            for (;;)
            {
                var c = cursor.Next();
                if (cursor.Eof)
                {
                    return false;
                }

                if (c == ']')
                {
                    return SplitDotted(name.ToString(), out section, out subsection);
                }

                if (IsSpace(c))
                {
                    if (!SplitDotted(name.ToString(), out section, out var dotted) || !TryParseQuotedSubsection(cursor, c, out var quoted))
                    {
                        return false;
                    }

                    subsection = dotted is null ? quoted : dotted + "." + quoted;
                    return true;
                }

                if (!IsKeyChar(c) && c != '.')
                {
                    return false;
                }

                name.Append(char.ToLowerInvariant(c));
            }
        }

        private static bool SplitDotted(string name, out string section, out string subsection)
        {
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            section = dot < 0 ? name : name[..dot];
            subsection = dot < 0 ? null : name[(dot + 1)..];
            return section.Length > 0;
        }

        private static bool TryParseQuotedSubsection(Cursor cursor, char c, out string subsection)
        {
            subsection = null;
            do
            {
                if (c == '\n')
                {
                    return false;
                }

                c = cursor.Next();
            }
            while (IsSpace(c));

            if (c != '"')
            {
                return false;
            }

            var value = new StringBuilder();
            for (;;)
            {
                c = cursor.Next();
                if (c == '\n')
                {
                    return false;
                }

                if (c == '"')
                {
                    break;
                }

                if (c == '\\')
                {
                    c = cursor.Next();
                    if (c == '\n')
                    {
                        return false;
                    }
                }

                value.Append(c);
            }

            subsection = value.ToString();
            return cursor.Next() == ']';
        }

        private static bool TryParseKeyValue(Cursor cursor, char first, out string key, out string value)
        {
            value = null;
            var name = new StringBuilder().Append(char.ToLowerInvariant(first));
            char c;
            for (;;)
            {
                c = cursor.Next();
                if (cursor.Eof || !IsKeyChar(c))
                {
                    break;
                }

                name.Append(char.ToLowerInvariant(c));
            }

            key = name.ToString();
            while (c is ' ' or '\t')
            {
                c = cursor.Next();
            }

            if (c == '\n')
            {
                return true;
            }

            if (c != '=')
            {
                return false;
            }

            value = ParseValue(cursor);
            return value is not null;
        }

        // Leading and trailing blanks are dropped, inner ones kept; quotes group, `#` or `;`
        // outside quotes starts a comment, `\` escapes `\ " n t b` or joins the next line.
        // Null on a newline inside quotes or an unknown escape.
        private static string ParseValue(Cursor cursor)
        {
            var value = new StringBuilder();
            var quote = false;
            var comment = false;
            var spaces = 0;
            for (;;)
            {
                var c = cursor.Next();
                if (c == '\n')
                {
                    return quote ? null : value.ToString();
                }

                if (comment)
                {
                    continue;
                }

                if (IsSpace(c) && !quote)
                {
                    if (value.Length > 0)
                    {
                        spaces++;
                    }

                    continue;
                }

                if (!quote && c is ';' or '#')
                {
                    comment = true;
                    continue;
                }

                value.Append(' ', spaces);
                spaces = 0;
                if (c == '\\')
                {
                    c = cursor.Next();
                    switch (c)
                    {
                        case '\n':
                            continue;
                        case 't':
                            c = '\t';
                            break;
                        case 'b':
                            c = '\b';
                            break;
                        case 'n':
                            c = '\n';
                            break;
                        case '\\' or '"':
                            break;
                        default:
                            return null;
                    }

                    value.Append(c);
                    continue;
                }

                if (c == '"')
                {
                    quote = !quote;
                    continue;
                }

                value.Append(c);
            }
        }

        private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r';

        private static bool IsKeyChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '-';

        // As git reads it: CRLF is one newline, a leading BOM is skipped, and the end of the
        // text reads as a newline with Eof set.
        private sealed class Cursor(string text)
        {
            private const char ByteOrderMark = (char)0xFEFF;

            private int _index = text.Length > 0 && text[0] == ByteOrderMark ? 1 : 0;

            public bool Eof { get; private set; }

            public char Next()
            {
                if (_index >= text.Length)
                {
                    Eof = true;
                    return '\n';
                }

                var c = text[_index++];
                if (c == '\r' && _index < text.Length && text[_index] == '\n')
                {
                    _index++;
                    return '\n';
                }

                return c;
            }
        }
    }
}
