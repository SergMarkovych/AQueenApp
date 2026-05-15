using System.Collections.Concurrent;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;

namespace AQueen.Tests.Mocks
{
    // Programmable IAnthropicMessagesClient. Tests enqueue scripted outcomes
    // (success or transient / non-transient throw); the Gateway pulls them in
    // call order. Exercises retry, audit, cost calc and error paths with no HTTP.
    internal sealed class FakeAnthropicClient : IAnthropicMessagesClient
    {
        private readonly ConcurrentQueue<Func<AnthropicCallResult>> _script = new();

        public int CallCount { get; private set; }

        public FakeAnthropicClient EnqueueSuccess(
            int inputTokens = 100,
            int outputTokens = 50,
            int cacheReadTokens = 0,
            int cacheCreationTokens = 0,
            StopReason stopReason = StopReason.EndTurn,
            string responseText = "ok")
        {
            var result = new AnthropicCallResult(
                Content: [new TextBlock(responseText)],
                StopReason: stopReason,
                InputTokens: inputTokens,
                OutputTokens: outputTokens,
                CacheReadTokens: cacheReadTokens,
                CacheCreationTokens: cacheCreationTokens);
            _script.Enqueue(() => result);
            return this;
        }

        public FakeAnthropicClient EnqueueThrow(Exception ex)
        {
            _script.Enqueue(() => throw ex);
            return this;
        }

        public Task<AnthropicCallResult> CallAsync(
            ModelRequest request,
            string modelId,
            string apiKey,
            CancellationToken ct)
        {
            CallCount++;
            if (!_script.TryDequeue(out var step))
            {
                throw new InvalidOperationException(
                    $"FakeAnthropicClient: call #{CallCount} but no scripted outcome left.");
            }

            return Task.FromResult(step());
        }
    }

    internal sealed class CollectingAuditor : IModelCallAuditor
    {
        public List<ModelCallAuditRow> Rows { get; } = [];

        public Task WriteAsync(ModelCallAuditRow row, CancellationToken ct)
        {
            Rows.Add(row);
            return Task.CompletedTask;
        }
    }

    internal sealed class FixedSecretProvider(string name, string value) : ISecretProvider
    {
        public Task<string> GetSecretAsync(string requested, CancellationToken ct)
        {
            if (!string.Equals(requested, name, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Test expected secret '{name}', got '{requested}'.");
            }

            return Task.FromResult(value);
        }
    }

    internal static class ModelRequestFactory
    {
        public static ModelRequest Minimal(string modelProfileRef = "claude-sonnet-4-6")
        {
            return new ModelRequest(
                RunId: Ulid.New(),
                ContractId: Ulid.New(),
                TaskId: Ulid.New(),
                StepNumber: 1,
                CallerActorId: "test",
                ModelProfileRef: modelProfileRef,
                SystemPrompt: [new SystemPromptPart("you are a test", null)],
                Messages: [new Message(MessageRole.User, [new TextBlock("hello")])],
                Tools: [],
                MaxOutputTokens: 128,
                Temperature: null,
                StopSequences: [],
                CacheStrategy: CacheStrategy.None);
        }
    }
}
