using AQueen.Types.Ids;

namespace AQueen.App.Engine.ModelGateway;

// Debug-only sink for raw model request and response bodies. Disabled by
// default; enable via ModelGateway:CaptureBodies = true.
//
// When enabled, each successful gateway call appends a JSON line to
// runs/<runId>/model-bodies.jsonl with the raw request payload and the raw
// response payload as the wire-format strings. CallId cross-references the
// hash-only row in model-calls.jsonl. Intended for diagnosing wire-format
// quirks where the audit hash isn't enough (e.g. xLAM-2 array-shape tool
// calls, Qwen GGUF double-brace artifacts, Ollama content-fallback shapes).
//
// Failure-path capture (the body of a non-2xx response) is a future
// follow-up; v1 only captures the success path.
public interface IModelBodyCapturer
{
    Task WriteAsync(
        Ulid runId,
        Ulid callId,
        int attempt,
        string requestJson,
        string responseJson,
        CancellationToken ct);
}
