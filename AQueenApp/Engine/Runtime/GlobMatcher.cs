namespace AQueen.App.Engine.Runtime;

// v1 glob matcher. Only handles the pattern shapes that appear in v0-plan §3.2:
//   "**"          — match anything under workingDir
//   "<prefix>/**" — match anything under <prefix>/ (relative to workingDir)
// AB#913: and "**/<name>", a file name at any depth, compared ignoring case; <name> may hold one
// '*' ("**/*.csproj", "**/Directory.Build.*"). The "Clean up code" freeze names build files so.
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

        if (pattern.StartsWith(AnyDepth, StringComparison.Ordinal))
        {
            return NameMatches(normalized[(normalized.LastIndexOf('/') + 1)..], pattern[AnyDepth.Length..]);
        }

        if (pattern.EndsWith("/**", StringComparison.Ordinal))
        {
            var prefix = pattern[..^"/**".Length] + "/";
            return normalized.StartsWith(prefix, StringComparison.Ordinal);
        }

        return string.Equals(normalized, pattern, StringComparison.Ordinal);
    }

    private const string AnyDepth = "**/";

    private static bool NameMatches(string name, string namePattern)
    {
        var star = namePattern.IndexOf('*', StringComparison.Ordinal);
        if (star < 0)
        {
            return string.Equals(name, namePattern, StringComparison.OrdinalIgnoreCase);
        }

        var prefix = namePattern[..star];
        var suffix = namePattern[(star + 1)..];
        return name.Length >= prefix.Length + suffix.Length
            && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }
}
