using System.Net;
using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Gateway;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#822 model provenance: every audit row names the gateway that actually served
    // the attempt (provider + host[:port]), a failed-over call is attributed to the
    // backup that served it, and a host never carries userinfo, path or query.
    [TestClass]
    public class ModelProvenanceTests
    {
        private const string OllamaReply =
            """{"model":"qwen3:8b","message":{"role":"assistant","content":"ok"},"done":true,"done_reason":"stop","prompt_eval_count":3,"eval_count":2}""";

        private const string LlamaCppReply =
            """{"model":"model.gguf","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}""";

        [TestMethod]
        public async Task Ollama_SuccessfulCall_AuditsOllamaProviderAndBaseAddressAuthority()
        {
            // Arrange
            var auditor = new CollectingAuditor();
            var sut = Ollama("http://localhost:11434/", HttpStatusCode.OK, OllamaReply, auditor);

            // Act
            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var row = auditor.Rows.Single();
            Assert.AreEqual("ollama", row.Provider);
            Assert.AreEqual("localhost:11434", row.Host);
        }

        [TestMethod]
        public async Task Ollama_BaseAddressWithCredentialsAndQuery_AuditsAuthorityOnly()
        {
            // Arrange
            var auditor = new CollectingAuditor();
            var sut = Ollama("http://admin:hunter2@gpu-box:11434/?key=SECRETKEY", HttpStatusCode.OK, OllamaReply, auditor);

            // Act
            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var json = JsonSerializer.Serialize(auditor.Rows.Single(), AQueenJson.Options);
            Assert.AreEqual("gpu-box:11434", auditor.Rows.Single().Host);
            Assert.IsFalse(json.Contains("hunter2", StringComparison.Ordinal), json);
            Assert.IsFalse(json.Contains("admin", StringComparison.Ordinal), json);
            Assert.IsFalse(json.Contains("SECRETKEY", StringComparison.Ordinal), json);
        }

        [TestMethod]
        public async Task LlamaCpp_SuccessfulCall_AuditsLlamaCppProviderAndBaseAddressAuthority()
        {
            // Arrange
            var auditor = new CollectingAuditor();
            var sut = LlamaCpp("http://127.0.0.1:8080/", HttpStatusCode.OK, LlamaCppReply, auditor);

            // Act
            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var row = auditor.Rows.Single();
            Assert.AreEqual("llamacpp", row.Provider);
            Assert.AreEqual("127.0.0.1:8080", row.Host);
        }

        [TestMethod]
        public async Task LlamaCpp_FailedCall_StillAuditsProviderAndStrippedHost()
        {
            // Arrange — 400 is non-transient: one terminal "failed" row.
            var auditor = new CollectingAuditor();
            var sut = LlamaCpp("http://user:pass@llama-host:8080/v1?api_key=SECRETKEY", HttpStatusCode.BadRequest, "{}", auditor);

            // Act
            await Assert.ThrowsExactlyAsync<HttpRequestException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            // Assert
            var row = auditor.Rows.Single();
            Assert.AreEqual("failed", row.Outcome);
            Assert.AreEqual("llamacpp", row.Provider);
            Assert.AreEqual("llama-host:8080", row.Host);
        }

        [TestMethod]
        public async Task FallbackGateway_PrimaryFails_ServedCallIsAttributedToTheBackup()
        {
            // Arrange — the Anthropic primary rejects with a provider-config 401 (fails
            // over); the Ollama backup serves. Both gateways audit into one sink.
            var auditor = new CollectingAuditor();
            var anthropic = new AnthropicModelGateway(
                secrets: new FixedSecretProvider("ANTHROPIC_API_KEY", "fake-key"),
                client: new FakeAnthropicClient().EnqueueThrow(
                    new HttpRequestException("401", inner: null, statusCode: HttpStatusCode.Unauthorized)),
                pricing: new ModelPricingTable(),
                auditor: auditor,
                clock: TimeProvider.System,
                jitter: new Random(Seed: 42));
            var ollama = Ollama("http://localhost:11434/", HttpStatusCode.OK, OllamaReply, auditor);
            var sut = new FallbackGateway(
                [new GatewayProvider("anthropic", anthropic), new GatewayProvider("ollama", ollama)],
                Options.Create(new GatewayResilienceOptions()),
                TimeProvider.System);

            // Act
            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var served = auditor.Rows.Single(r => r.CallId == response.CallId);
            Assert.AreEqual("success", served.Outcome);
            Assert.AreEqual("ollama", served.Provider);
            Assert.AreEqual("localhost:11434", served.Host);
            var failed = auditor.Rows.Single(r => r.CallId != response.CallId);
            Assert.AreEqual("anthropic", failed.Provider);
            Assert.AreEqual("api.anthropic.com", failed.Host);
        }

        [TestMethod]
        public void PreAB822Row_DeserializesWithNullProviderAndHost()
        {
            // Arrange — the rescue fixture predates the provenance fields.
            var line = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RunDetail", "model-calls.jsonl")).First();

            // Act
            var row = JsonSerializer.Deserialize<ModelCallAuditRow>(line, AQueenJson.Options);

            // Assert
            Assert.AreEqual("sonnet", row.ModelId);
            Assert.IsNull(row.Provider);
            Assert.IsNull(row.Host);
        }

        [TestMethod]
        [DataRow("http://localhost:11434", "localhost:11434")]
        [DataRow("https://api.anthropic.com/", "api.anthropic.com")]
        [DataRow("http://user:pass@gpu-box:8080/v1/chat?key=SECRET#frag", "gpu-box:8080")]
        [DataRow("http://[::1]:8080/", "[::1]:8080")]
        [DataRow("not a url", null)]
        [DataRow("", null)]
        [DataRow(null, null)]
        public void HostOf_BaseUrl_IsTheAuthorityOnly(string baseUrl, string expected)
        {
            // Act
            var host = ModelProviders.HostOf(baseUrl);

            // Assert
            Assert.AreEqual(expected, host);
        }

        [TestMethod]
        [DataRow("localhost:11434", true)]
        [DataRow("127.0.0.1:8080", true)]
        [DataRow("[::1]:8080", true)]
        [DataRow("gpu-box:11434", false)]
        [DataRow("10.0.0.5:11434", false)]
        [DataRow(null, false)]
        public void IsLoopback_Host_DetectsLoopbackOnly(string host, bool expected)
        {
            // Act
            var loopback = ModelProviders.IsLoopback(host);

            // Assert
            Assert.AreEqual(expected, loopback);
        }

        private static OllamaModelGateway Ollama(string baseAddress, HttpStatusCode status, string body, CollectingAuditor auditor)
            => new(
                new StubHttpClientFactory(baseAddress, status, body),
                new OllamaSettings { BaseUrl = baseAddress, Model = "qwen3:8b" },
                auditor,
                new NullModelBodyCapturer(),
                TimeProvider.System,
                new Random(Seed: 42));

        private static LlamaCppModelGateway LlamaCpp(string baseAddress, HttpStatusCode status, string body, CollectingAuditor auditor)
            => new(
                new StubHttpClientFactory(baseAddress, status, body),
                new LlamaCppSettings { BaseUrl = baseAddress, ModelLabel = "llamacpp" },
                auditor,
                new NullModelBodyCapturer(),
                TimeProvider.System,
                new Random(Seed: 42));

        // Hands out clients over a canned-response handler, with the BaseAddress DI
        // would set from the provider's BaseUrl.
        private sealed class StubHttpClientFactory(string baseAddress, HttpStatusCode status, string body) : IHttpClientFactory
        {
            public HttpClient CreateClient(string name)
                => new(new StubHandler(status, body), disposeHandler: true) { BaseAddress = new Uri(baseAddress) };
        }

        private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
