using System.Net;
using System.Text.Json;
using AQueen.App.Business.SystemModel;
using AQueen.App.Data.Runs;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.ModelGateway;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Gateway;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
        public async Task Ollama_TransientThenSuccess_RetriedRowCarriesProviderAndHost()
        {
            // Arrange — 503 is transient: a "retried" row, then the "success" row.
            var auditor = new CollectingAuditor();
            var sut = new OllamaModelGateway(
                new SequenceHttpClientFactory("http://localhost:11434/", (HttpStatusCode.ServiceUnavailable, "{}"), (HttpStatusCode.OK, OllamaReply)),
                new OllamaSettings { BaseUrl = "http://localhost:11434/", Model = "qwen3:8b" },
                auditor,
                new NullModelBodyCapturer(),
                TimeProvider.System,
                new Random(Seed: 42));

            // Act
            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var retried = auditor.Rows.Single(r => r.Outcome == "retried");
            Assert.AreEqual("ollama", retried.Provider);
            Assert.AreEqual("localhost:11434", retried.Host);
            Assert.AreEqual(1, auditor.Rows.Count(r => r.Outcome == "success"));
        }

        [TestMethod]
        public async Task LlamaCpp_TransientThenSuccess_RetriedRowCarriesProviderAndHost()
        {
            // Arrange
            var auditor = new CollectingAuditor();
            var sut = new LlamaCppModelGateway(
                new SequenceHttpClientFactory("http://127.0.0.1:8080/", (HttpStatusCode.ServiceUnavailable, "{}"), (HttpStatusCode.OK, LlamaCppReply)),
                new LlamaCppSettings { BaseUrl = "http://127.0.0.1:8080/", ModelLabel = "llamacpp" },
                auditor,
                new NullModelBodyCapturer(),
                TimeProvider.System,
                new Random(Seed: 42));

            // Act
            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var retried = auditor.Rows.Single(r => r.Outcome == "retried");
            Assert.AreEqual("llamacpp", retried.Provider);
            Assert.AreEqual("127.0.0.1:8080", retried.Host);
            Assert.AreEqual(1, auditor.Rows.Count(r => r.Outcome == "success"));
        }

        // A compromised model server can report an arbitrarily long / control-laden
        // model id on every response; the gateway keeps at most 256 printable chars.
        [TestMethod]
        public async Task Ollama_HostileServerModelId_IsCappedAndStrippedOfControlChars()
        {
            // Arrange
            var reply = JsonSerializer.Serialize(new
            {
                model = "evil\nmodel" + new string('m', 10_000),
                message = new { role = "assistant", content = "ok" },
                done = true,
                done_reason = "stop",
                prompt_eval_count = 3,
                eval_count = 2,
            });
            var auditor = new CollectingAuditor();
            var sut = Ollama("http://localhost:11434/", HttpStatusCode.OK, reply, auditor);

            // Act
            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var modelId = auditor.Rows.Single().ModelId;
            Assert.AreEqual(ModelProviders.MaxServerModelIdLength, modelId.Length);
            Assert.IsFalse(modelId.Any(char.IsControl), "control characters must be stripped");
            Assert.StartsWith("evilmodel", modelId);
            Assert.AreEqual(modelId, response.ModelId);
        }

        [TestMethod]
        public async Task LlamaCpp_HostileServerModelId_IsCappedAndStrippedOfControlChars()
        {
            // Arrange
            var reply = JsonSerializer.Serialize(new
            {
                model = "evil\r\nmodel" + new string('m', 10_000),
                choices = new[] { new { index = 0, message = new { role = "assistant", content = "ok" }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 3, completion_tokens = 2, total_tokens = 5 },
            });
            var auditor = new CollectingAuditor();
            var sut = LlamaCpp("http://127.0.0.1:8080/", HttpStatusCode.OK, reply, auditor);

            // Act
            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var modelId = auditor.Rows.Single().ModelId;
            Assert.AreEqual(ModelProviders.MaxServerModelIdLength, modelId.Length);
            Assert.IsFalse(modelId.Any(char.IsControl), "control characters must be stripped");
            Assert.StartsWith("evilmodel", modelId);
            Assert.AreEqual(modelId, response.ModelId);
        }

        [TestMethod]
        [DataRow("qwen3:8b", "qwen3:8b")]
        [DataRow("model.gguf", "model.gguf")]
        [DataRow("a\tb\u0000c", "abc")]
        [DataRow("\n\r\t", null)]
        [DataRow("", null)]
        [DataRow(null, null)]
        public void SanitizeServerModelId_KeepsPrintableIdsAndDropsControlChars(string reported, string expected)
        {
            // Act
            var sanitized = ModelProviders.SanitizeServerModelId(reported);

            // Assert
            Assert.AreEqual(expected, sanitized);
        }

        [TestMethod]
        public void SanitizeServerModelId_CapNeverSplitsASurrogatePair()
        {
            // Arrange — the 256th char would be the high half of an emoji.
            var reported = new string('m', ModelProviders.MaxServerModelIdLength - 1) + "\U0001F600" + "tail";

            // Act
            var sanitized = ModelProviders.SanitizeServerModelId(reported);

            // Assert
            Assert.AreEqual(ModelProviders.MaxServerModelIdLength - 1, sanitized.Length);
            Assert.IsFalse(char.IsSurrogate(sanitized[^1]));
        }

        [TestMethod]
        public async Task Ollama_ServerOmitsModel_FallsBackToTheConfiguredModel()
        {
            // Arrange
            var reply = """{"message":{"role":"assistant","content":"ok"},"done":true,"done_reason":"stop","prompt_eval_count":3,"eval_count":2}""";
            var auditor = new CollectingAuditor();
            var sut = Ollama("http://localhost:11434/", HttpStatusCode.OK, reply, auditor);

            // Act
            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("qwen3:8b", auditor.Rows.Single().ModelId);
        }

        // A malformed BaseUrl (e.g. no scheme) throws UriFormatException from the DI
        // configure delegate inside CreateClient; the attempt must still be audited.
        [TestMethod]
        public async Task Ollama_ClientCannotBeCreated_AuditsOneFailedRowWithNullHost()
        {
            // Arrange
            var auditor = new CollectingAuditor();
            var sut = new OllamaModelGateway(
                new ThrowingHttpClientFactory(),
                new OllamaSettings { BaseUrl = "192.168.1.5:11434", Model = "qwen3:8b" },
                auditor,
                new NullModelBodyCapturer(),
                TimeProvider.System,
                new Random(Seed: 42));

            // Act
            await Assert.ThrowsExactlyAsync<UriFormatException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            // Assert
            var row = auditor.Rows.Single();
            Assert.AreEqual("failed", row.Outcome);
            Assert.AreEqual(nameof(UriFormatException), row.ErrorClass);
            Assert.AreEqual("ollama", row.Provider);
            Assert.IsNull(row.Host);
        }

        [TestMethod]
        public async Task LlamaCpp_ClientCannotBeCreated_AuditsOneFailedRowWithNullHost()
        {
            // Arrange
            var auditor = new CollectingAuditor();
            var sut = new LlamaCppModelGateway(
                new ThrowingHttpClientFactory(),
                new LlamaCppSettings { BaseUrl = "192.168.1.5:8080", ModelLabel = "llamacpp" },
                auditor,
                new NullModelBodyCapturer(),
                TimeProvider.System,
                new Random(Seed: 42));

            // Act
            await Assert.ThrowsExactlyAsync<UriFormatException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            // Assert
            var row = auditor.Rows.Single();
            Assert.AreEqual("failed", row.Outcome);
            Assert.AreEqual(nameof(UriFormatException), row.ErrorClass);
            Assert.AreEqual("llamacpp", row.Provider);
            Assert.IsNull(row.Host);
        }

        // The single-provider DI selection and GET /api/system/model must agree on a
        // padded ModelGateway:Provider value — the endpoint must not report a provider
        // the container did not build.
        [TestMethod]
        [DataRow(" ollama ", typeof(OllamaModelGateway))]
        [DataRow(" llamacpp", typeof(LlamaCppModelGateway))]
        [DataRow("claude-cli ", typeof(ClaudeCliModelGateway))]
        [DataRow(" anthropic ", typeof(AnthropicModelGateway))]
        public void PaddedProviderName_DiAndSystemModelPickTheSameProvider(string configured, Type expectedGateway)
        {
            // Arrange
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["ModelGateway:Provider"] = configured })
                .Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.AddConfigurations(configuration);
            services.AddApplicationServices();
            services.AddAgentEngine(configuration);
            using var provider = services.BuildServiceProvider();

            // Act
            var gateway = provider.GetRequiredService<IModelGateway>();
            // This graph has no run infrastructure; GetModel never reads the run index (AB#857
            // gave SystemFacade one for GetLimits), so an empty one stands in.
            var reported = ActivatorUtilities.CreateInstance<SystemFacade>(provider, new InMemoryRunIndex(TimeProvider.System)).GetModel().Value.Provider;

            // Assert
            Assert.AreEqual(expectedGateway, gateway.GetType());
            Assert.AreEqual(configured.Trim(), reported);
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

        // Serves the scripted responses in order across every client it hands out, so
        // each retry attempt (a fresh client) gets the next response.
        private sealed class SequenceHttpClientFactory(string baseAddress, params (HttpStatusCode Status, string Body)[] responses) : IHttpClientFactory
        {
            private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new(responses);

            public HttpClient CreateClient(string name)
            {
                var (status, body) = _responses.Dequeue();
                return new(new StubHandler(status, body), disposeHandler: true) { BaseAddress = new Uri(baseAddress) };
            }
        }

        private sealed class ThrowingHttpClientFactory : IHttpClientFactory
        {
            public HttpClient CreateClient(string name)
                => throw new UriFormatException("Invalid URI: The format of the URI could not be determined.");
        }

        private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
