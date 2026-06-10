using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Ants.Ide;

// list_files handler. Shallow (one level) directory listing so the model can
// see the actual working-dir layout instead of inventing one. Standard cache /
// build directories are filtered out — the model rarely cares about them and
// they bloat the output.
//
// Added in response to a live-run failure where qwen2.5:7b invented
// `src/SampleProject/Calculator.cs` because the contract bound said `src/**`
// and that pattern matches the typical .NET project layout. With list_files
// the model can ground its guess in the actual file tree.
public sealed class ListFilesHandler : IActionHandler
{
    // Build / cache directories we don't want in the listing. Shared single
    // source of truth with FileBaseline (AB#313) — see BuildArtifactDirs.
    private static readonly HashSet<string> ExcludedDirs = BuildArtifactDirs.Names;

    // Per-call cap so the model never gets flooded.
    private const int MaxEntries = 200;

    public ActionKind Kind => ActionKind.ListFiles;

    public Task<HandlerResult> ExecuteAsync(
        JsonElement input,
        ExecutionContract contract,
        CancellationToken ct)
    {
        var relPath = input.TryGetProperty("path", out var pathProp)
            ? pathProp.GetString() ?? "."
            : ".";
        // Normalize blank / whitespace to "."
        if (string.IsNullOrWhiteSpace(relPath))
        {
            relPath = ".";
        }

        var rootFull = Path.GetFullPath(contract.Environment.WorkingDir);
        var fullPath = Path.GetFullPath(Path.Combine(rootFull, relPath));
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        // Bounds already checked path is under the allowed glob; double-check
        // it didn't escape the working dir via `..` etc. The root dir itself is a
        // valid listing target, so equality counts as contained.
        if (!string.Equals(fullPath, rootFull, StringComparison.Ordinal)
            && !fullPath.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            return Task.FromResult(new HandlerResult(
                Ok: false,
                Output: EmptyJson(),
                Error: $"resolved path '{fullPath}' escaped workingDir '{rootFull}'."));
        }

        if (!Directory.Exists(fullPath))
        {
            return Task.FromResult(new HandlerResult(
                Ok: false,
                Output: EmptyJson(),
                Error: $"directory not found: '{relPath}'."));
        }

        var entries = new JsonArray();
        var added = 0;
        var truncated = false;

        // Order: directories first (alphabetical), then files (alphabetical).
        // Stable order matters so the audit ledger compares cleanly across runs.
        var directoryInfo = new DirectoryInfo(fullPath);
        foreach (var dir in directoryInfo.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (ExcludedDirs.Contains(dir.Name))
            {
                continue;
            }
            if (added >= MaxEntries)
            {
                truncated = true;
                break;
            }
            entries.Add(new JsonObject { ["name"] = dir.Name, ["kind"] = "dir" });
            added++;
        }
        if (!truncated)
        {
            foreach (var file in directoryInfo.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (added >= MaxEntries)
                {
                    truncated = true;
                    break;
                }
                entries.Add(new JsonObject { ["name"] = file.Name, ["kind"] = "file" });
                added++;
            }
        }

        var output = new JsonObject
        {
            ["path"] = relPath,
            ["entries"] = entries,
            ["truncated"] = truncated,
        };

        return Task.FromResult(new HandlerResult(
            Ok: true,
            Output: JsonSerializer.SerializeToElement(output),
            Error: null));
    }

    private static JsonElement EmptyJson() => JsonDocument.Parse("{}").RootElement;
}
