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
