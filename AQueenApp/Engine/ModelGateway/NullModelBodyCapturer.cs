using AQueen.Types.Ids;

namespace AQueen.App.Engine.ModelGateway;

// Default IModelBodyCapturer when ModelGateway:CaptureBodies is false.
// Returns Task.CompletedTask without touching disk.
public sealed class NullModelBodyCapturer : IModelBodyCapturer
{
    public Task WriteAsync(
        Ulid runId,
        Ulid callId,
        int attempt,
        string requestJson,
        string responseJson,
        CancellationToken ct)
        => Task.CompletedTask;
}
