using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.Ants.Ide;

// create_file handler (AB#867). Adds a NEW file with exactly the given content and
// nothing else: a path that already exists, as a file or a directory and in any
// letter case, is refused, so an existing file is only ever changed through
// edit_file's compare-and-swap or replace_in_file's unique match.
//
// Containment is FileEditing.TryEnsureContained, the same check the other write
// handlers use. Missing parent directories are created, then containment is checked
// again on the now-existing chain before anything is written. The content goes to a
// temp file in the target directory and is renamed into place without overwrite, so
// a file that appears between the existence check and the rename is not replaced.
public sealed class CreateFileHandler : IActionHandler
{
    internal const int MaxContentBytes = 1024 * 1024;

    // The model-facing tool description, shared by the IdeAnt and BaselineAnt catalogues.
    internal const string ToolDescription =
        "Create a NEW file. Input: { path, content }. content is written exactly as given (UTF-8, at most 1 MiB). "
        + "Missing parent directories inside the working dir are created. A path that already exists, in any "
        + "letter case, is rejected (no write): change an existing file with replace_in_file or edit_file. "
        + "Output: { path, bytesWritten, sha256, created }.";

    private static readonly char[] SegmentSeparators = ['/', '\\'];

    public ActionKind Kind => ActionKind.CreateFile;

    public async Task<HandlerResult> ExecuteAsync(
        JsonElement input,
        ExecutionContract contract,
        CancellationToken ct)
    {
        var path = input.GetProperty("path").GetString()!;
        var content = input.GetProperty("content").GetString()!;
        var workingDir = contract.Environment.WorkingDir;

        var bytes = Encoding.UTF8.GetBytes(content);
        if (bytes.Length > MaxContentBytes)
        {
            return Fail($"content is {bytes.Length} bytes; create_file accepts at most {MaxContentBytes} bytes.");
        }

        if (InvalidSegment(path) is { } invalid)
        {
            return Fail($"'{path}' is not a valid file path: segment '{invalid}' contains a character a file name cannot hold.");
        }

        if (!FileEditing.TryEnsureContained(workingDir, path, out var fullPath, out var escapeError))
        {
            return Fail(escapeError);
        }

        if (ExistingName(fullPath) is { } existing)
        {
            return AlreadyExists(path, existing);
        }

        var dir = Path.GetDirectoryName(fullPath)!;
        string? tmp = null;
        try
        {
            Directory.CreateDirectory(dir);

            if (!FileEditing.TryEnsureContained(workingDir, path, out fullPath, out escapeError))
            {
                return Fail(escapeError);
            }

            tmp = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);

            if (ExistingName(fullPath) is { } raced)
            {
                return AlreadyExists(path, raced);
            }

            File.Move(tmp, fullPath, overwrite: false);
            tmp = null;
        }
        catch (IOException) when (ExistingName(fullPath) is { } raced)
        {
            return AlreadyExists(path, raced);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail($"could not create '{path}': {ex.Message}");
        }
        finally
        {
            if (tmp is not null)
            {
                TryDelete(tmp);
            }
        }

        var output = new JsonObject
        {
            ["path"] = path,
            ["bytesWritten"] = bytes.Length,
            ["sha256"] = FileEditing.ContentSha256(bytes),
            ["created"] = true,
        };

        return new HandlerResult(
            Ok: true,
            Output: JsonSerializer.SerializeToElement(output),
            Error: null);
    }

    // The entry already at fullPath's name in its directory, compared case-insensitively
    // on every platform: a case-variant sibling would break a checkout on Windows or
    // macOS and is never what a new file means. Null when nothing is there.
    private static string? ExistingName(string fullPath)
    {
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            return Path.GetFileName(fullPath);
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null || !Directory.Exists(parent))
        {
            return null;
        }

        var name = Path.GetFileName(fullPath);
        foreach (var entry in Directory.EnumerateFileSystemEntries(parent))
        {
            var entryName = Path.GetFileName(entry);
            if (string.Equals(entryName, name, StringComparison.OrdinalIgnoreCase))
            {
                return entryName;
            }
        }

        return null;
    }

    // ':' is refused on every platform too: on Windows it names an alternate data
    // stream of another file.
    private static string? InvalidSegment(string path)
    {
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var segment in path.Split(SegmentSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.IndexOfAny(invalid) >= 0 || segment.Contains(':', StringComparison.Ordinal))
            {
                return segment;
            }
        }

        return null;
    }

    private static HandlerResult AlreadyExists(string path, string existing)
        => Fail($"'{path}' already exists (as '{existing}'); create_file only adds new files. "
            + "Change an existing file with replace_in_file or edit_file.");

    private static HandlerResult Fail(string? error)
        => new(Ok: false, Output: JsonDocument.Parse("{}").RootElement, Error: error);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
