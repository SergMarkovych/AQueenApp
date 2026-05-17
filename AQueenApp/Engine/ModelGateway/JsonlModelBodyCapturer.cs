using System.Text;
using System.Text.Json;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.ModelGateway;

// IModelBodyCapturer implementation that writes one JSON line per call to
// runs/<runId>/model-bodies.jsonl. Wired when ModelGateway:CaptureBodies is
// true. Each line has shape:
//   { "callId": "<ulid>", "attempt": <int>, "requestJson": "...", "responseJson": "..." }
// where requestJson and responseJson are the raw wire-format strings (the
// gateway-shaped payload sent to / received from the inference server).
public sealed class JsonlModelBodyCapturer : IModelBodyCapturer
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _runsRoot;

    public JsonlModelBodyCapturer(string runsRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(runsRoot);
        _runsRoot = runsRoot;
    }

    public async Task WriteAsync(
        Ulid runId,
        Ulid callId,
        int attempt,
        string requestJson,
        string responseJson,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var runDir = Path.Combine(_runsRoot, runId.Value);
        Directory.CreateDirectory(runDir);

        var path = Path.Combine(runDir, "model-bodies.jsonl");
        var line = JsonSerializer.Serialize(new
        {
            callId = callId.Value,
            attempt,
            requestJson,
            responseJson,
        }) + "\n";

        await File.AppendAllTextAsync(path, line, Utf8NoBom, ct).ConfigureAwait(false);
    }
}
