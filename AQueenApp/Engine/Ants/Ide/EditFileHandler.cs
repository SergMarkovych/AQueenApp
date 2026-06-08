using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.Ants.Ide;

// edit_file handler. Compare-and-swap on the file's current content, but the
// CAS check is for CONTENT drift, not FORMATTING drift. Two formatting things
// LLMs reliably mangle are tolerated on the equality test and re-applied on
// the write:
//   - line endings (LF vs CRLF vs CR) — many models normalize to LF
//   - trailing newlines at EOF — many models trim them
// The write preserves the original file's convention for both. Any real
// semantic drift (different characters, different content) still fails CAS.
//
// The write itself goes to a temp file in the same directory and renames
// into place to avoid half-written files on crash.
public sealed class EditFileHandler : IActionHandler
{
    public ActionKind Kind => ActionKind.EditFile;

    public async Task<HandlerResult> ExecuteAsync(
        JsonElement input,
        ExecutionContract contract,
        CancellationToken ct)
    {
        var path = input.GetProperty("path").GetString()!;
        var oldContent = input.GetProperty("oldContent").GetString()!;
        var newContent = input.GetProperty("newContent").GetString()!;

        var fullPath = Path.GetFullPath(Path.Combine(contract.Environment.WorkingDir, path));
        var rootFull = Path.GetFullPath(contract.Environment.WorkingDir);
        // Anchor the containment check on a trailing separator so a sibling dir that
        // merely shares a name-prefix ("...\proj-evil" vs "...\proj") is NOT treated as
        // inside. Both paths come from GetFullPath, so the casing/prefix is consistent.
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            return new HandlerResult(
                Ok: false,
                Output: JsonDocument.Parse("{}").RootElement,
                Error: $"resolved path '{fullPath}' escaped workingDir '{rootFull}'.");
        }

        if (!File.Exists(fullPath))
        {
            return new HandlerResult(
                Ok: false,
                Output: JsonDocument.Parse("{}").RootElement,
                Error: $"file not found: '{path}'.");
        }

        var current = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);

        // CAS: compare line-ending-normalized, trailing-newline-stripped content.
        // Real character-level drift still fails.
        if (!string.Equals(Canonicalize(current), Canonicalize(oldContent), StringComparison.Ordinal))
        {
            return new HandlerResult(
                Ok: false,
                Output: JsonDocument.Parse("{}").RootElement,
                Error: "oldContent does not match current file content (mental-model drift; re-read the file).");
        }

        // Preserve the file's original line-ending convention and trailing-newline
        // presence on write.
        var convention = DetectLineEndingConvention(current);
        var hadTrailingNewline = HasTrailingNewline(current);
        var body = ApplyLineEndingConvention(StripTrailingNewlines(newContent), convention);
        var contentToWrite = hadTrailingNewline ? body + LineEnding(convention) : body;

        var dir = Path.GetDirectoryName(fullPath)!;
        var tmp = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        var bytes = Encoding.UTF8.GetBytes(contentToWrite);
        await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
        File.Move(tmp, fullPath, overwrite: true);

        var output = new JsonObject
        {
            ["path"] = path,
            ["bytesWritten"] = bytes.Length,
            ["patchApplied"] = true,
        };

        return new HandlerResult(
            Ok: true,
            Output: JsonSerializer.SerializeToElement(output),
            Error: null);
    }

    private enum LineEndingConvention { Lf, Crlf, Cr }

    private static LineEndingConvention DetectLineEndingConvention(string text)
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

    private static string Canonicalize(string text)
        => StripTrailingNewlines(NormalizeLineEndings(text));

    private static string NormalizeLineEndings(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string StripTrailingNewlines(string text)
    {
        var end = text.Length;
        while (end > 0 && (text[end - 1] == '\n' || text[end - 1] == '\r'))
        {
            end--;
        }
        return text[..end];
    }

    private static bool HasTrailingNewline(string text)
        => text.Length > 0 && (text[^1] == '\n' || text[^1] == '\r');

    private static string ApplyLineEndingConvention(string text, LineEndingConvention convention)
    {
        var lf = NormalizeLineEndings(text);
        return convention switch
        {
            LineEndingConvention.Crlf => lf.Replace("\n", "\r\n", StringComparison.Ordinal),
            LineEndingConvention.Cr => lf.Replace('\n', '\r'),
            _ => lf,
        };
    }

    private static string LineEnding(LineEndingConvention convention) => convention switch
    {
        LineEndingConvention.Crlf => "\r\n",
        LineEndingConvention.Cr => "\r",
        _ => "\n",
    };
}
