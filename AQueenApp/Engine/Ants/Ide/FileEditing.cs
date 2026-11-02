using System.Security.Cryptography;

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
        => TryContain(workingDir, relativePath, directory: false, out fullPath, out error);

    // Directory variant (list_files): the root itself is a valid target, and the
    // target is resolved as a directory chain rather than as a leaf file.
    internal static bool TryEnsureContainedDirectory(
        string workingDir,
        string relativePath,
        out string fullPath,
        out string? error)
        => TryContain(workingDir, relativePath, directory: true, out fullPath, out error);

    private static bool TryContain(
        string workingDir,
        string relativePath,
        bool directory,
        out string fullPath,
        out string? error)
    {
        // ':' never belongs in a working-dir-relative path: it names a drive or an NTFS
        // stream ("link::$INDEX_ALLOCATION"), and a stream suffix hides a junction from
        // ResolveLinkTarget, so the resolved-space check below would see a plain dir.
        if (relativePath.Contains(':', StringComparison.Ordinal))
        {
            fullPath = Path.GetFullPath(workingDir);
            error = $"'{relativePath}' is not a valid path: ':' (a drive or an NTFS stream suffix) is not allowed.";
            return false;
        }

        fullPath = Path.GetFullPath(Path.Combine(workingDir, relativePath));
        if (directory)
        {
            fullPath = Path.TrimEndingDirectorySeparator(fullPath);
        }
        var rootFull = Path.GetFullPath(workingDir);

        // Anchor the containment check on a trailing separator so a sibling dir that
        // merely shares a name-prefix ("...\proj-evil" vs "...\proj") is NOT treated as
        // inside. Both paths come from GetFullPath, so the casing/prefix is consistent.
        if (!IsUnder(fullPath, rootFull, allowRoot: directory))
        {
            error = $"resolved path '{fullPath}' escaped workingDir '{rootFull}'.";
            return false;
        }

        // Authoritative check: resolve reparse points on BOTH the target and the root,
        // then compare in resolved space. Resolving the root too means a symlinked
        // ANCESTOR of workingDir doesn't cause a false escape, while a symlink/junction
        // UNDER workingDir pointing outside is correctly rejected — including a
        // junctioned PARENT directory, which a leaf-only resolve missed.
        var realRoot = ResolveDirChain(rootFull);
        var realPath = directory ? ResolveRealDir(fullPath) : ResolveRealPath(fullPath);
        if (Unresolved(realRoot) || Unresolved(realPath) || !IsUnder(realPath, realRoot, allowRoot: directory))
        {
            error = $"resolved path '{realPath}' escaped workingDir '{rootFull}'.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsUnder(string path, string root, bool allowRoot)
    {
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return path.StartsWith(rootWithSep, StringComparison.Ordinal)
            || (allowRoot && string.Equals(path, Path.TrimEndingDirectorySeparator(root), StringComparison.Ordinal));
    }

    // A path that cannot be contained in any workingDir — returned on a resolution
    // failure (e.g. a symlink cycle) so containment fails CLOSED rather than open.
    private static readonly string ResolutionFailedSentinel =
        Path.Combine(Path.GetTempPath(), "__aqueen_unresolved__", Guid.NewGuid().ToString("N"));

    // The sentinel can surface as a prefix (an ancestor failed to resolve), and the root
    // and target can share it, so it is refused explicitly rather than by IsUnder.
    private static bool Unresolved(string path)
        => path.StartsWith(ResolutionFailedSentinel, StringComparison.Ordinal);

    // Canonicalize fullPath by resolving reparse points on the leaf AND every ancestor
    // directory — a junctioned/symlinked PARENT (e.g. src/out -> outside) escapes even
    // when the leaf file itself is not a link, so resolving only the leaf is unsafe.
    private static string ResolveRealPath(string fullPath)
    {
        try
        {
            var parent = Path.GetDirectoryName(fullPath);
            if (parent is null)
            {
                return fullPath;
            }

            var realParent = ResolveDirChain(parent);
            var leafPath = Path.GetFullPath(Path.Combine(realParent, Path.GetFileName(fullPath)));

            // If the leaf itself is a link, chase it too.
            if (File.Exists(leafPath))
            {
                var leafTarget = new FileInfo(leafPath).ResolveLinkTarget(returnFinalTarget: true);
                if (leafTarget is not null)
                {
                    return Path.GetFullPath(leafTarget.FullName);
                }
            }
            return leafPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ResolutionFailedSentinel;
        }
    }

    private static string ResolveRealDir(string fullPath)
    {
        try
        {
            return ResolveDirChain(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ResolutionFailedSentinel;
        }
    }

    // Resolve a directory's canonical path, chasing reparse points on it AND its
    // ancestors (recursing toward the root) so nested junctions resolve fully.
    private static string ResolveDirChain(string dir)
    {
        if (Directory.Exists(dir))
        {
            // ResolveLinkTarget throws on a drive root the recursion walks up to; a non-link
            // dir that throws is kept as a non-link. A reparse point that throws fails CLOSED:
            // an unresolved link must never fall back to its lexical path.
            var info = new DirectoryInfo(dir);
            FileSystemInfo? target;
            try
            {
                target = info.ResolveLinkTarget(returnFinalTarget: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return ResolutionFailedSentinel;
                }
                target = null;
            }
            if (target is not null)
            {
                return Path.GetFullPath(target.FullName);
            }

            var parent = Path.GetDirectoryName(dir);
            if (parent is null)
            {
                return dir;
            }
            return Path.GetFullPath(Path.Combine(ResolveDirChain(parent), Path.GetFileName(dir)));
        }

        // Not a visible dir: walk on lexically only when the name is truly absent (or a
        // plain file). A name that can't be statted, or a link, must not be treated as
        // missing, or a junction hidden by an ACL would be compared lexically.
        bool isLink;
        try
        {
            isLink = File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            isLink = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ResolutionFailedSentinel;
        }
        if (isLink)
        {
            try
            {
                var linkTarget = new DirectoryInfo(dir).ResolveLinkTarget(returnFinalTarget: true);
                return linkTarget is null ? ResolutionFailedSentinel : Path.GetFullPath(linkTarget.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ResolutionFailedSentinel;
            }
        }

        var p = Path.GetDirectoryName(dir);
        if (p is null)
        {
            return dir;
        }
        return Path.GetFullPath(Path.Combine(ResolveDirChain(p), Path.GetFileName(dir)));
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

    // The content a handler writes: `content` re-shaped to `original`'s single
    // line-ending convention and trailing-newline presence.
    internal static string ReapplyFormatting(string original, string content)
    {
        var convention = DetectLineEndingConvention(original);
        var body = ApplyLineEndingConvention(StripTrailingNewlines(content), convention);
        return HasTrailingNewline(original) ? body + LineEnding(convention) : body;
    }

    // Reported by the write handlers as "sha256" so the diff snapshotter verifies a
    // replay by content identity, not just length.
    internal static string ContentSha256(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal readonly record struct ReplaceOutcome(int MatchCount, string? Content);

    // replace_in_file's find/replace, pure so the diff snapshotter can replay a
    // ledger's replaces with the handler's exact semantics. Matches in LF-space;
    // Content is the file as written (original formatting re-applied) and is only
    // set when MatchCount is exactly 1.
    internal static ReplaceOutcome ReplaceExactlyOnce(string current, string oldString, string newString)
    {
        var currentLf = NormalizeLineEndings(current);
        var oldLf = NormalizeLineEndings(oldString);
        var newLf = NormalizeLineEndings(newString);

        var count = CountOccurrences(currentLf, oldLf);
        if (count != 1)
        {
            return new ReplaceOutcome(count, null);
        }

        var index = currentLf.IndexOf(oldLf, StringComparison.Ordinal);
        var replacedLf = string.Concat(currentLf.AsSpan(0, index), newLf, currentLf.AsSpan(index + oldLf.Length));
        return new ReplaceOutcome(1, ReapplyFormatting(current, replacedLf));
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        if (needle.Length == 0) { return 0; }

        var count = 0;
        var from = 0;
        while (true)
        {
            var i = haystack.IndexOf(needle, from, StringComparison.Ordinal);
            if (i < 0) { break; }
            count++;
            from = i + needle.Length;
        }
        return count;
    }
}
