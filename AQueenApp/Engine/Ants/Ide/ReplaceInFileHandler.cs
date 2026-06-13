using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.Ants.Ide;

// replace_in_file handler. A targeted find/replace alternative to edit_file's
// whole-file compare-and-swap: the model supplies a unique snippet (oldString)
// and its replacement (newString). The safety property is the exactly-one-match
// guard — matching in LF-space, the handler replaces ONLY when oldString occurs
// exactly once. Zero matches or multiple matches are rejected with feedback so
// the model can re-read and disambiguate rather than risk the wrong edit.
//
// Matching is done in LF-space (CRLF/CR normalized) so the model's line-ending
// drift never causes a false miss; the write re-applies the file's original
// line-ending convention and trailing-newline presence. The write goes to a
// temp file in the same directory and renames into place to avoid half-written
// files on crash.
public sealed class ReplaceInFileHandler : IActionHandler
{
    public ActionKind Kind => ActionKind.ReplaceInFile;

    public async Task<HandlerResult> ExecuteAsync(
        JsonElement input,
        ExecutionContract contract,
        CancellationToken ct)
    {
        var path = input.GetProperty("path").GetString()!;
        var oldString = input.GetProperty("oldString").GetString()!;
        var newString = input.GetProperty("newString").GetString()!;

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

        // No-op guard: a find/replace where oldString canonically equals newString
        // would change nothing. Reject it with feedback rather than burning a step.
        if (string.Equals(FileEditing.Canonicalize(oldString), FileEditing.Canonicalize(newString), StringComparison.Ordinal))
        {
            return new HandlerResult(
                Ok: false,
                Output: JsonDocument.Parse("{}").RootElement,
                Error: "replace is a no-op: oldString equals newString.");
        }

        // Match in LF-space so the model's line-ending drift never causes a false miss.
        var currentLf = FileEditing.NormalizeLineEndings(current);
        var oldLf = FileEditing.NormalizeLineEndings(oldString);
        var newLf = FileEditing.NormalizeLineEndings(newString);

        var count = CountOccurrences(currentLf, oldLf);
        if (count == 0)
        {
            return new HandlerResult(
                Ok: false,
                Output: JsonDocument.Parse("{}").RootElement,
                Error: "oldString not found in file — re-read the file and copy an exact snippet.");
        }
        if (count > 1)
        {
            return new HandlerResult(
                Ok: false,
                Output: JsonDocument.Parse("{}").RootElement,
                Error: $"oldString matches {count} times — include more surrounding context so it is unique.");
        }

        var index = currentLf.IndexOf(oldLf, StringComparison.Ordinal);
        var replacedLf = string.Concat(currentLf.AsSpan(0, index), newLf, currentLf.AsSpan(index + oldLf.Length));

        // Re-apply the file's original line-ending convention and trailing-newline
        // presence on write.
        var convention = FileEditing.DetectLineEndingConvention(current);
        var hadTrailingNewline = FileEditing.HasTrailingNewline(current);
        var body = FileEditing.ApplyLineEndingConvention(FileEditing.StripTrailingNewlines(replacedLf), convention);
        var contentToWrite = hadTrailingNewline ? body + FileEditing.LineEnding(convention) : body;

        var dir = Path.GetDirectoryName(fullPath)!;
        var tmp = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        var bytes = Encoding.UTF8.GetBytes(contentToWrite);
        await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
        File.Move(tmp, fullPath, overwrite: true);

        var output = new JsonObject
        {
            ["path"] = path,
            ["occurrencesReplaced"] = 1,
            ["bytesWritten"] = bytes.Length,
        };

        return new HandlerResult(
            Ok: true,
            Output: JsonSerializer.SerializeToElement(output),
            Error: null);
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
