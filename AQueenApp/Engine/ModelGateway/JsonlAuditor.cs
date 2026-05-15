using System.Text;
using System.Text.Json;
using AQueen.Types.Gateway;
using AQueen.Types.Serialization;

namespace AQueen.App.Engine.ModelGateway;

// Real auditor: writes one JSON line per call attempt to
// runs/<runId>/model-calls.jsonl. Append-only; honors partial-line tolerance
// on the read side per spec §5.1.
public sealed class JsonlAuditor : IModelCallAuditor
{
    // Encoding.UTF8 would emit a BOM on the first append to a new file —
    // breaks third-party JSONL tooling. Use a BOM-suppressing UTF-8.
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _runsRoot;

    public JsonlAuditor(string runsRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(runsRoot);
        _runsRoot = runsRoot;
    }

    public async Task WriteAsync(ModelCallAuditRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        ct.ThrowIfCancellationRequested();

        var runDir = Path.Combine(_runsRoot, row.RunId.Value);
        Directory.CreateDirectory(runDir);

        var path = Path.Combine(runDir, "model-calls.jsonl");
        var line = JsonSerializer.Serialize(row, AQueenJson.Options) + "\n";

        // Buffer then single write — see spec §5.1: partial line on crash is
        // tolerable on read but writes themselves shouldn't be split.
        await File.AppendAllTextAsync(path, line, Utf8NoBom, ct).ConfigureAwait(false);
    }
}
