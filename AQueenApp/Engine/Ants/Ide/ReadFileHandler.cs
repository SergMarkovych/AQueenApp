using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.Ants.Ide;

// read_file handler. Bounds were already enforced by ActionDispatcher
// (no .. traversal, relative-only, glob match). Here containment is re-checked
// with FileEditing.TryEnsureContained, which resolves links, and the file is read
// with shared-read access.
public sealed class ReadFileHandler : IActionHandler
{
    public ActionKind Kind => ActionKind.ReadFile;

    public async Task<HandlerResult> ExecuteAsync(
        JsonElement input,
        ExecutionContract contract,
        CancellationToken ct)
    {
        var path = input.GetProperty("path").GetString()
            ?? throw new InvalidOperationException("input.path missing (should be caught by SchemaValidator).");

        if (!FileEditing.TryEnsureContained(contract.Environment.WorkingDir, path, out var fullPath, out var escapeError))
        {
            return new HandlerResult(
                Ok: false,
                Output: JsonDocument.Parse("{}").RootElement,
                Error: escapeError);
        }

        if (!File.Exists(fullPath))
        {
            return new HandlerResult(
                Ok: false,
                Output: JsonDocument.Parse("{}").RootElement,
                Error: $"file not found: '{path}'.");
        }

        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);
        using var reader = new StreamReader(stream);
        var content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

        var output = new JsonObject
        {
            ["path"]      = path,
            ["bytesRead"] = content.Length,
            ["content"]   = content,
        };

        return new HandlerResult(
            Ok: true,
            Output: JsonSerializer.SerializeToElement(output),
            Error: null);
    }
}
