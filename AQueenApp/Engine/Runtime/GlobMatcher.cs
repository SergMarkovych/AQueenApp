namespace AQueen.App.Engine.Runtime;

// v1 glob matcher. Only handles two pattern shapes that appear in v0-plan §3.2:
//   "**"          — match anything under workingDir
//   "<prefix>/**" — match anything under <prefix>/ (relative to workingDir)
// More complex patterns will arrive when a real demo needs them; replace with
// Microsoft.Extensions.FileSystemGlobbing then.
internal static class GlobMatcher
{
    public static bool Matches(string relativePath, string pattern)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(pattern);

        var normalized = relativePath.Replace('\\', '/');

        // A comma-separated pattern is an OR-list of single globs: the path is
        // editable if it falls under ANY editable root the layout derives.
        if (pattern.Contains(',', StringComparison.Ordinal))
        {
            foreach (var part in pattern.Split(','))
            {
                var sub = part.Trim();
                if (sub.Length > 0 && MatchesSingle(normalized, sub))
                {
                    return true;
                }
            }

            return false;
        }

        return MatchesSingle(normalized, pattern);
    }

    private static bool MatchesSingle(string normalized, string pattern)
    {
        if (pattern == "**")
        {
            return true;
        }

        if (pattern.EndsWith("/**", StringComparison.Ordinal))
        {
            var prefix = pattern[..^"/**".Length] + "/";
            return normalized.StartsWith(prefix, StringComparison.Ordinal);
        }

        return string.Equals(normalized, pattern, StringComparison.Ordinal);
    }
}
