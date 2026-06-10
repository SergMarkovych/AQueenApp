using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.Ants.Ide;

// read_file handler. Bounds were already enforced by ActionDispatcher
// (no .. traversal, relative-only, glob match). Here we resolve the path
// inside workingDir and read the file with shared-read access.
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

        var fullPath = Path.GetFullPath(Path.Combine(contract.Environment.WorkingDir, path));
        var rootFull = Path.GetFullPath(contract.Environment.WorkingDir);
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
