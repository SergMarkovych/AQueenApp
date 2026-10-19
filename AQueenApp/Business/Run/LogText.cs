using System.Globalization;
using System.Text;

namespace AQueen.App.Business.Run
{
    // Caller-supplied text (e.g. a run's workingDir) bound into a log template is
    // written raw by the console sink, so a CR/LF in it could forge a log line.
    // Escape every control / line-separator char before logging it (AB#809).
    internal static class LogText
    {
        internal static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value) || !value.Any(NeedsEscape))
            {
                return value;
            }

            var builder = new StringBuilder(value.Length + 8);
            foreach (var c in value)
            {
                switch (c)
                {
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (NeedsEscape(c))
                        {
                            builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(c);
                        }

                        break;
                }
            }

            return builder.ToString();
        }

        private static bool NeedsEscape(char c)
            => char.IsControl(c) || c is '\u2028' or '\u2029';
    }
}
