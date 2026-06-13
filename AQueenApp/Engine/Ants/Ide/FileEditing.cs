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

    // Shared sandbox-containment check for the file-mutation handlers. The lexical
    // GetFullPath + trailing-sep StartsWith gate is necessary but NOT sufficient:
    // GetFullPath does not resolve reparse points, so a symlink/junction UNDER
    // workingDir pointing outside it passes the lexical check and the subsequent
    // File.Move/WriteAllBytes would follow the link and write outside the sandbox.
    // So after the lexical gate we resolve the final link target of the file (or its
    // nearest existing ancestor dir, for the defensive new-file case) and re-run the
    // same trailing-sep StartsWith on the real path.
    internal static bool TryEnsureContained(
        string workingDir,
        string relativePath,
        out string fullPath,
        out string? error)
    {
        fullPath = Path.GetFullPath(Path.Combine(workingDir, relativePath));
        var rootFull = Path.GetFullPath(workingDir);

        // Anchor the containment check on a trailing separator so a sibling dir that
        // merely shares a name-prefix ("...\proj-evil" vs "...\proj") is NOT treated as
        // inside. Both paths come from GetFullPath, so the casing/prefix is consistent.
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            error = $"resolved path '{fullPath}' escaped workingDir '{rootFull}'.";
            return false;
        }

        // Resolve reparse points and re-check. ResolveLinkTarget(true) returns null when
        // the path is not a link, so fall back to the path as-is in that case.
        var realPath = ResolveRealPath(fullPath);
        if (!realPath.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            error = $"resolved path '{realPath}' escaped workingDir '{rootFull}'.";
            return false;
        }

        error = null;
        return true;
    }

    private static string ResolveRealPath(string fullPath)
    {
        if (File.Exists(fullPath))
        {
            var resolved = new FileInfo(fullPath).ResolveLinkTarget(returnFinalTarget: true);
            return resolved?.FullName ?? fullPath;
        }

        // New-file case (edit/replace require existence, so this is defensive): resolve the
        // nearest existing ancestor directory's final target, then re-append the unresolved
        // tail so a junctioned parent can't smuggle the write outside the sandbox.
        var dir = Path.GetDirectoryName(fullPath);
        while (dir is not null && !Directory.Exists(dir))
        {
            dir = Path.GetDirectoryName(dir);
        }
        if (dir is null)
        {
            return fullPath;
        }

        var resolvedDir = new DirectoryInfo(dir).ResolveLinkTarget(returnFinalTarget: true);
        if (resolvedDir is null)
        {
            return fullPath;
        }

        var tail = Path.GetRelativePath(dir, fullPath);
        return Path.GetFullPath(Path.Combine(resolvedDir.FullName, tail));
    }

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
