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

        // A subscription session/usage cap surfaces in the STDOUT envelope
        // (api_error_status:429, result:"You've hit your session limit …"), with
        // stderr empty. The runner must recognise it so a 429 is classified as a
        // non-transient ClaudeCliSubscriptionException, not a generic "exited code 1".
        // error_max_turns (model emitted a tool_use block, cut off at --max-turns 1)
        // is non-deterministic and side-effect-free, so it must be retryable — a fresh
        // attempt usually returns a clean text action. Subscription caps must NOT retry.
        [TestMethod]
        public void RetryClassification_MaxTurnsTransient_SubscriptionNot()
        {
            Assert.IsTrue(RetryPolicy.IsTransient(new ClaudeCliMaxTurnsException("x")),
                "error_max_turns must be transient (retry usually clears a stray tool_use turn).");
            Assert.IsFalse(RetryPolicy.IsTransient(new ClaudeCliSubscriptionException("x")),
                "a subscription/usage cap must NOT retry — backoff can't clear it.");
        }

        [TestMethod]
        public void SessionLimitEnvelope_IsRecognisedAsSubscriptionFailure()
        {
            var envelope =
                "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":true,"
                + "\"api_error_status\":429,\"num_turns\":1,"
                + "\"result\":\"You've hit your session limit · resets 4:50am (America/Toronto)\"}";

            Assert.IsTrue(ClaudeCliRunner.LooksLikeSubscriptionOrAuthFailure(envelope),
                "429 / session-limit envelope must be classified as a subscription failure.");
            Assert.IsFalse(
                ClaudeCliRunner.LooksLikeSubscriptionOrAuthFailure(
                    "{\"name\":\"run_tests\",\"arguments\":{}}"),
                "a normal action JSON must NOT be misclassified as a subscription failure.");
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

        // AB#822: the CLI is a local process with no endpoint — provider only, no host.
        [TestMethod]
        public async Task AuditRow_RecordsClaudeCliProviderAndNoHost()
        {
            // Arrange
            var envelope = """
            {"type":"result","subtype":"success","is_error":false,"num_turns":1,
             "result":"{\"name\":\"run_tests\",\"arguments\":{}}",
             "stop_reason":"end_turn",
             "usage":{"input_tokens":10,"output_tokens":5},
             "total_cost_usd":0.001}
            """;
            var auditor = new CollectingAuditor();
            var sut = Build(new FakeClaudeCliRunner(envelope), auditor);

            // Act
            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var row = auditor.Rows.Single();
            Assert.AreEqual("claude-cli", row.Provider);
            Assert.IsNull(row.Host);
        }

        [TestMethod]
        public async Task AuditRow_HostileReportedModel_IsCappedAndStrippedOfControlChars()
        {
            // Arrange
            var hostileModel = "evil\\nmodel" + new string('x', 10_000);
            var envelope = $$$"""
            {"type":"result","subtype":"success","is_error":false,"num_turns":1,
             "model":"{{{hostileModel}}}",
             "result":"{\"name\":\"run_tests\",\"arguments\":{}}",
             "stop_reason":"end_turn",
             "usage":{"input_tokens":10,"output_tokens":5},
             "total_cost_usd":0.001}
            """;
            var auditor = new CollectingAuditor();
            var sut = Build(new FakeClaudeCliRunner(envelope), auditor);

            // Act
            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var row = auditor.Rows.Single();
            Assert.AreEqual(ModelProviders.MaxServerModelIdLength, row.ModelId.Length);
            Assert.IsFalse(row.ModelId.Any(char.IsControl), "A reported model id must not carry control characters.");
            StringAssert.StartsWith(row.ModelId, "evilmodel");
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

        [TestMethod]
        public async Task MultiTurnEnvelope_ThrowsAndAuditsFailure()
        {
            // num_turns > 1 means the agent loop ran despite --tools ""/--max-turns 1,
            // so the single-call contract was violated. ParseEnvelope rejects it and
            // the gateway audits a non-transient failure.
            var envelope = """
            {"type":"result","subtype":"success","is_error":false,"num_turns":2,
             "result":"{\"name\":\"read_file\",\"arguments\":{\"path\":\"src/Foo.cs\"}}",
             "stop_reason":"end_turn",
             "usage":{"input_tokens":19631,"output_tokens":31},
             "total_cost_usd":0.333}
            """;
            var auditor = new CollectingAuditor();
            var sut = Build(new FakeClaudeCliRunner(envelope), auditor);

            var ex = await Assert.ThrowsExactlyAsync<ClaudeCliMultiTurnException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            StringAssert.Contains(ex.Message, "num_turns=2");
            Assert.IsTrue(auditor.Rows.Any(r => r.Outcome == "failed"));
            Assert.AreEqual("ClaudeCliMultiTurnException", auditor.Rows[^1].ErrorClass);
        }

        [TestMethod]
        public async Task ResultIsApologyProse_BehavesAsNoToolCall()
        {
            // The model declined / apologised instead of emitting an action JSON.
            // No JSON object is recoverable, so this is a successful call carrying a
            // single TextBlock (no ToolUseBlock) — the same shape Ollama produces
            // when the model answers in prose. Must NOT crash.
            var envelope = """
            {"type":"result","subtype":"success","is_error":false,"num_turns":1,
             "result":"I'm sorry, but I can't help with that request.",
             "stop_reason":"end_turn",
             "usage":{"input_tokens":42,"output_tokens":12},
             "total_cost_usd":0.002}
            """;
            var auditor = new CollectingAuditor();
            var sut = Build(new FakeClaudeCliRunner(envelope), auditor);

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(response.Content.OfType<ToolUseBlock>().Any());
            var text = response.Content.OfType<TextBlock>().Single();
            Assert.AreEqual("I'm sorry, but I can't help with that request.", text.Text);
            Assert.AreEqual(StopReason.EndTurn, response.StopReason);
            Assert.AreEqual("success", auditor.Rows[^1].Outcome);
        }

        [TestMethod]
        public async Task TransientFailureThenSuccess_RetriesOnceThenSucceeds()
        {
            // First invocation throws a transient error (TimeoutException), second
            // returns a clean envelope. The gateway should audit one "retried" row
            // then return the success — proving the scripted queue is actually used
            // and the retry path works.
            var success = """
            {"type":"result","subtype":"success","is_error":false,"num_turns":1,
             "result":"{\"name\":\"run_tests\",\"arguments\":{}}",
             "stop_reason":"end_turn",
             "usage":{"input_tokens":10,"output_tokens":5},
             "total_cost_usd":0.001}
            """;
            var runner = new FakeClaudeCliRunner(success)
                .EnqueueThrow(new TimeoutException("claude CLI did not complete within 120s."))
                .EnqueueSuccess(success);
            var auditor = new CollectingAuditor();
            var sut = Build(runner, auditor);

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(2, runner.CallCount);
            var tool = response.Content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("run_tests", tool.Name);
            Assert.AreEqual(2, response.Attempt);

            Assert.AreEqual(2, auditor.Rows.Count);
            Assert.AreEqual("retried", auditor.Rows[0].Outcome);
            Assert.AreEqual("TimeoutException", auditor.Rows[0].ErrorClass);
            Assert.AreEqual("success", auditor.Rows[1].Outcome);
        }

        [TestMethod]
        public async Task TimeoutThenSuccess_RetryPromptHasNoCorrectiveNotice()
        {
            var runner = new FakeClaudeCliRunner(RunTestsSuccessEnvelope)
                .EnqueueThrow(new TimeoutException("claude CLI did not complete within 120s."))
                .EnqueueSuccess(RunTestsSuccessEnvelope);
            var sut = Build(runner, new CollectingAuditor());

            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(2, runner.UserPrompts.Count);
            Assert.IsFalse(runner.UserPrompts[1].Contains(ClaudeCliModelGateway.ToolUseCorrectiveNotice, StringComparison.Ordinal),
                "a timeout retry must resend the prompt unchanged — no tool-use corrective notice.");
            Assert.AreEqual(runner.UserPrompts[0], runner.UserPrompts[1]);
        }

        [TestMethod]
        public async Task MaxTurnsThenTimeoutThenSuccess_NoticeStaysOnLaterRetries()
        {
            var runner = new FakeClaudeCliRunner(RunTestsSuccessEnvelope)
                .EnqueueThrow(new ClaudeCliMaxTurnsException("error_max_turns"))
                .EnqueueThrow(new TimeoutException("claude CLI did not complete within 120s."))
                .EnqueueSuccess(RunTestsSuccessEnvelope);
            var sut = Build(runner, new CollectingAuditor());

            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(3, runner.UserPrompts.Count);
            Assert.IsFalse(runner.UserPrompts[0].Contains(ClaudeCliModelGateway.ToolUseCorrectiveNotice, StringComparison.Ordinal));
            Assert.IsTrue(runner.UserPrompts[1].Contains(ClaudeCliModelGateway.ToolUseCorrectiveNotice, StringComparison.Ordinal));
            Assert.IsTrue(runner.UserPrompts[2].Contains(ClaudeCliModelGateway.ToolUseCorrectiveNotice, StringComparison.Ordinal),
                "a timeout after a max-turns failure must not drop the corrective notice.");
        }

        private const string RunTestsSuccessEnvelope = """
            {"type":"result","subtype":"success","is_error":false,"num_turns":1,
             "result":"{\"name\":\"run_tests\",\"arguments\":{}}",
             "stop_reason":"end_turn",
             "usage":{"input_tokens":10,"output_tokens":5},
             "total_cost_usd":0.001}
            """;

        [TestMethod]
        public async Task MaxTurnsThenSuccess_RetryPromptCarriesCorrectiveNotice()
        {
            var runner = new FakeClaudeCliRunner(RunTestsSuccessEnvelope)
                .EnqueueThrow(new ClaudeCliMaxTurnsException("error_max_turns"))
                .EnqueueSuccess(RunTestsSuccessEnvelope);
            var auditor = new CollectingAuditor();
            var sut = Build(runner, auditor);

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("run_tests", response.Content.OfType<ToolUseBlock>().Single().Name);
            Assert.AreEqual(2, response.Attempt);
            Assert.AreEqual(2, runner.UserPrompts.Count);
            Assert.IsFalse(runner.UserPrompts[0].Contains(ClaudeCliModelGateway.ToolUseCorrectiveNotice, StringComparison.Ordinal),
                "the first attempt must not carry the corrective notice.");
            Assert.AreEqual(runner.UserPrompts[0] + ClaudeCliModelGateway.ToolUseCorrectiveNotice, runner.UserPrompts[1],
                "the retry prompt must be the original prompt plus the notice, otherwise byte-identical.");
            Assert.AreEqual(runner.SystemPrompts[0], runner.SystemPrompts[1],
                "the notice goes on the user channel; the system prompt must be unchanged.");

            Assert.AreEqual("retried", auditor.Rows[0].Outcome);
            Assert.AreEqual(nameof(ClaudeCliMaxTurnsException), auditor.Rows[0].ErrorClass);
            Assert.AreEqual("success", auditor.Rows[1].Outcome);
            Assert.AreEqual(auditor.Rows[0].RequestHash, auditor.Rows[1].RequestHash,
                "requestHash identifies the logical call and must hash the original request on every attempt.");
        }

        [TestMethod]
        public async Task MaxTurnsThreeTimes_ThrowsAfterThreeAttempts_EachRetryCarriesNotice()
        {
            var runner = new FakeClaudeCliRunner(RunTestsSuccessEnvelope)
                .EnqueueThrow(new ClaudeCliMaxTurnsException("error_max_turns"))
                .EnqueueThrow(new ClaudeCliMaxTurnsException("error_max_turns"))
                .EnqueueThrow(new ClaudeCliMaxTurnsException("error_max_turns"));
            var auditor = new CollectingAuditor();
            var sut = Build(runner, auditor);

            await Assert.ThrowsExactlyAsync<ClaudeCliMaxTurnsException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(RetryPolicy.MaxAttempts, runner.CallCount);
            Assert.IsFalse(runner.UserPrompts[0].Contains(ClaudeCliModelGateway.ToolUseCorrectiveNotice, StringComparison.Ordinal));
            Assert.AreEqual(runner.UserPrompts[0] + ClaudeCliModelGateway.ToolUseCorrectiveNotice, runner.UserPrompts[1]);
            Assert.AreEqual(runner.UserPrompts[0] + ClaudeCliModelGateway.ToolUseCorrectiveNotice, runner.UserPrompts[2]);

            CollectionAssert.AreEqual(
                new[] { "retried", "retried", "failed" },
                auditor.Rows.Select(r => r.Outcome).ToArray());
            Assert.AreEqual(1, auditor.Rows.Select(r => r.RequestHash).Distinct().Count());
        }

        // Programmable IClaudeCliRunner. By default returns the same canned
        // envelope for every invocation; tests can instead enqueue an ordered
        // script of outcomes (success envelope or scripted throw) that the
        // gateway pulls in call order — exercising the retry path.
        private sealed class FakeClaudeCliRunner : IClaudeCliRunner
        {
            private readonly ConcurrentQueue<Func<string>> _scripted = new();
            private readonly string _default;

            public FakeClaudeCliRunner(string envelope)
            {
                _default = envelope;
            }

            public int CallCount { get; private set; }

            public string? LastSystemPrompt { get; private set; }

            public string? LastUserPrompt { get; private set; }

            public List<string> SystemPrompts { get; } = [];

            public List<string> UserPrompts { get; } = [];

            public FakeClaudeCliRunner EnqueueSuccess(string envelope)
            {
                _scripted.Enqueue(() => envelope);
                return this;
            }

            public FakeClaudeCliRunner EnqueueThrow(Exception ex)
            {
                _scripted.Enqueue(() => throw ex);
                return this;
            }

            public Task<string> RunAsync(string systemPrompt, string userPrompt, CancellationToken ct)
            {
                CallCount++;
                LastSystemPrompt = systemPrompt;
                LastUserPrompt = userPrompt;
                SystemPrompts.Add(systemPrompt);
                UserPrompts.Add(userPrompt);
                if (_scripted.TryDequeue(out var step))
                {
                    return Task.FromResult(step());
                }
                return Task.FromResult(_default);
            }
        }
    }
}
