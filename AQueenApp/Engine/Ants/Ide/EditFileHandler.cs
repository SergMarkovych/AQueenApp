using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.Ants.Ide;

// edit_file handler. Atomic compare-and-swap: the on-disk file content must
// match input.oldContent EXACTLY before the write succeeds; otherwise the
// Ant's mental model has drifted and we refuse the edit. The write itself
// goes to a temp file in the same directory and renames into place to avoid
// half-written files on crash.
public sealed class EditFileHandler : IActionHandler
{
    public ActionKind Kind => ActionKind.EditFile;

    public async Task<HandlerResult> ExecuteAsync(
        JsonElement input,
        ExecutionContract contract,
        CancellationToken ct)
    {
        var path       = input.GetProperty("path").GetString()!;
        var oldContent = input.GetProperty("oldContent").GetString()!;
        var newContent = input.GetProperty("newContent").GetString()!;

        var fullPath = Path.GetFullPath(Path.Combine(contract.Environment.WorkingDir, path));
        var rootFull = Path.GetFullPath(contract.Environment.WorkingDir);
        if (!fullPath.StartsWith(rootFull, StringComparison.Ordinal))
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
        if (!string.Equals(current, oldContent, StringComparison.Ordinal))
        {
            return new HandlerResult(
                Ok: false,
                Output: JsonDocument.Parse("{}").RootElement,
                Error: "oldContent does not match current file content (mental-model drift; re-read the file).");
        }

        // Atomic CAS: write to .tmp in the same directory, then rename over.
        var dir = Path.GetDirectoryName(fullPath)!;
        var tmp = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        var bytes = Encoding.UTF8.GetBytes(newContent);
        await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
        File.Move(tmp, fullPath, overwrite: true);

        var output = new JsonObject
        {
            ["path"]         = path,
            ["bytesWritten"] = bytes.Length,
            ["patchApplied"] = true,
        };

        return new HandlerResult(
            Ok: true,
            Output: JsonSerializer.SerializeToElement(output),
            Error: null);
    }
}
