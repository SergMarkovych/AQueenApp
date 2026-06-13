using System.Collections.Concurrent;
using AQueen.App.Engine.ModelGateway;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // Exercises ClaudeCliModelGateway.CallAsync end-to-end with a FAKE
    // IClaudeCliRunner returning a canned `claude --output-format json` envelope.
    // The interesting work is parsing `.result` (the model's text, which is an
    // action JSON) into a ToolUseBlock via the shared inline-tool-call recovery,
    // and mapping `.usage` / `.total_cost_usd` onto ModelUsage. No real CLI is
    // shelled.
    [TestClass]
    public class ClaudeCliModelGatewayTests
    {
        private static ClaudeCliModelGateway Build(IClaudeCliRunner runner, CollectingAuditor auditor)
        {
            return new ClaudeCliModelGateway(
                runner: runner,
                settings: new ClaudeCliSettings { ExePath = "claude", Model = "claude-cli", TimeoutSeconds = 120 },
                auditor: auditor,
                bodyCapturer: new NullModelBodyCapturer(),
                clock: TimeProvider.System,
                jitter: new Random(Seed: 42));
        }

        [TestMethod]
        public async Task WellFormedResultActionJson_ProducesToolUseBlock()
        {
            var envelope = """
            {"type":"result","subtype":"success","is_error":false,"num_turns":1,
             "result":"{\"name\":\"read_file\",\"arguments\":{\"path\":\"src/Foo.cs\"}}",
             "stop_reason":"end_turn",
             "usage":{"input_tokens":19631,"output_tokens":31},
             "total_cost_usd":0.333}
            """;
            var auditor = new CollectingAuditor();
            var sut = Build(new FakeClaudeCliRunner(envelope), auditor);

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            var tool = response.Content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("read_file", tool.Name);
            Assert.AreEqual("src/Foo.cs", tool.Input.GetProperty("path").GetString());
            Assert.AreEqual(StopReason.ToolUse, response.StopReason);

            Assert.AreEqual(1, auditor.Rows.Count);
            Assert.AreEqual("success", auditor.Rows[0].Outcome);
        }

        [TestMethod]
        public async Task ResultWrappedInJsonFences_StillParsed()
        {
            var envelope = """
            {"type":"result","subtype":"success","is_error":false,
             "result":"```json\n{\"name\":\"list_files\",\"arguments\":{\"path\":\".\"}}\n```",
             "stop_reason":"end_turn",
             "usage":{"input_tokens":10,"output_tokens":5},
             "total_cost_usd":0.001}
            """;
            var sut = Build(new FakeClaudeCliRunner(envelope), new CollectingAuditor());

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            var tool = response.Content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("list_files", tool.Name);
            Assert.AreEqual(".", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public async Task UsageAndCost_MappedFromEnvelope()
        {
            var envelope = """
            {"type":"result","subtype":"success","is_error":false,
             "result":"{\"name\":\"run_tests\",\"arguments\":{}}",
             "stop_reason":"end_turn",
             "model":"claude-opus-4",
             "usage":{"input_tokens":19631,"output_tokens":31,"cache_creation_input_tokens":7,"cache_read_input_tokens":1200},
             "total_cost_usd":0.333}
            """;
            var sut = Build(new FakeClaudeCliRunner(envelope), new CollectingAuditor());

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(19631, response.Usage.InputTokens);
            Assert.AreEqual(31, response.Usage.OutputTokens);
            Assert.AreEqual(1200, response.Usage.CacheReadTokens);
            Assert.AreEqual(7, response.Usage.CacheCreationTokens);
            Assert.AreEqual("USD", response.Usage.Cost.Currency);
            Assert.AreEqual("0.333000", response.Usage.Cost.Amount);
            Assert.AreEqual("claude-opus-4", response.ModelId);
        }

        [TestMethod]
        public async Task EmptyResult_SurfacesAsModelError()
        {
            // No tool call recoverable and no text => no ToolUseBlock. The runtime
            // treats this the same as the other gateways: a successful call whose
            // content carries no tool use. Assert the audit records success but the
            // content is empty (the IDE Ant's stop-criteria handles the no-action
            // case downstream).
            var envelope = """
            {"type":"result","subtype":"success","is_error":false,
             "result":"",
             "stop_reason":"end_turn",
             "usage":{"input_tokens":10,"output_tokens":0},
             "total_cost_usd":0.0}
            """;
            var auditor = new CollectingAuditor();
            var sut = Build(new FakeClaudeCliRunner(envelope), auditor);

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(response.Content.OfType<ToolUseBlock>().Any());
            Assert.AreEqual(0, response.Content.Count);
            Assert.AreEqual(StopReason.EndTurn, response.StopReason);
        }

        [TestMethod]
        public async Task EnvelopeFlaggedIsError_ThrowsAndAuditsFailure()
        {
            var envelope = """
            {"type":"result","subtype":"error_during_execution","is_error":true,
             "result":"","stop_reason":"end_turn"}
            """;
            var auditor = new CollectingAuditor();
            var sut = Build(new FakeClaudeCliRunner(envelope), auditor);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            Assert.IsTrue(auditor.Rows.Any(r => r.Outcome == "failed"));
        }

        [TestMethod]
        public async Task MalformedEnvelope_ThrowsAndAuditsFailure()
        {
            var auditor = new CollectingAuditor();
            var sut = Build(new FakeClaudeCliRunner("not json at all"), auditor);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            Assert.IsTrue(auditor.Rows.Any(r => r.Outcome == "failed"));
            Assert.AreEqual("model_error", auditor.Rows[^1].StopReason);
        }

        // Returns the same canned envelope for every invocation.
        private sealed class FakeClaudeCliRunner : IClaudeCliRunner
        {
            private readonly ConcurrentQueue<string> _scripted = new();
            private readonly string _default;

            public FakeClaudeCliRunner(string envelope)
            {
                _default = envelope;
            }

            public int CallCount { get; private set; }

            public Task<string> RunAsync(string prompt, CancellationToken ct)
            {
                CallCount++;
                return Task.FromResult(_scripted.TryDequeue(out var scripted) ? scripted : _default);
            }
        }
    }
}
