using AQueen.App.Engine.ModelGateway;
using AQueen.Types.Gateway;

namespace AQueen.Tests.Mocks
{
    // Delegate-backed IModelGateway for engine tests. The test supplies a
    // responder that inspects each ModelRequest and returns a scripted
    // ModelResponse — no HTTP, fully deterministic.
    internal sealed class FakeModelGateway : IModelGateway
    {
        private readonly Func<ModelRequest, ModelResponse> _respond;

        public FakeModelGateway(Func<ModelRequest, ModelResponse> respond)
        {
            ArgumentNullException.ThrowIfNull(respond);
            _respond = respond;
        }

        public int CallCount { get; private set; }

        public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult(_respond(request));
        }
    }
}
