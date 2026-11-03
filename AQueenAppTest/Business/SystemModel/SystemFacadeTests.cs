using System.Text.Json;
using AQueen.App.Business.SystemModel;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.ModelGateway;
using AQueen.Messages;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.SystemModel
{
    // AB#822: GET /api/system/model's projection of the bound gateway options — the
    // effective primary provider (a fallback chain wins over ModelGateway:Provider,
    // as at DI registration), its default model, host and location, the fallback and
    // the escalation delegate, with no secret ever carried.
    [TestClass]
    public class SystemFacadeTests
    {
        [TestMethod]
        public void GetModel_DefaultAnthropic_IsTheDefaultProfileModelInTheCloud()
        {
            // Arrange
            var sut = Build(new Config());

            // Act
            var model = sut.GetModel().Value;

            // Assert
            Assert.AreEqual("anthropic", model.Provider);
            Assert.AreEqual("claude-sonnet-4-6", model.ModelId);
            Assert.AreEqual("api.anthropic.com", model.Host);
            Assert.AreEqual(ModelLocation.Cloud, model.Location);
            Assert.IsNull(model.Fallback);
        }

        [TestMethod]
        [DataRow("http://localhost:11434", "localhost:11434", ModelLocation.Local)]
        [DataRow("http://127.0.0.1:11434/", "127.0.0.1:11434", ModelLocation.Local)]
        [DataRow("http://gpu-box:11434", "gpu-box:11434", ModelLocation.Remote)]
        [DataRow("not a url", null, ModelLocation.Local)]
        public void GetModel_Ollama_IsTheConfiguredModelAtItsHost(string baseUrl, string expectedHost, ModelLocation expectedLocation)
        {
            // Arrange
            var sut = Build(new Config { Provider = "Ollama", Ollama = new OllamaSettings { BaseUrl = baseUrl, Model = "qwen3:8b" } });

            // Act
            var model = sut.GetModel().Value;

            // Assert
            Assert.AreEqual("ollama", model.Provider);
            Assert.AreEqual("qwen3:8b", model.ModelId);
            Assert.AreEqual(expectedHost, model.Host);
            Assert.AreEqual(expectedLocation, model.Location);
        }

        [TestMethod]
        public void GetModel_LlamaCpp_IsTheModelLabelAtItsHost()
        {
            // Arrange
            var sut = Build(new Config
            {
                Provider = "llamacpp",
                LlamaCpp = new LlamaCppSettings { BaseUrl = "http://localhost:8080", ModelLabel = "qwen-coder-gguf" },
            });

            // Act
            var model = sut.GetModel().Value;

            // Assert
            Assert.AreEqual("llamacpp", model.Provider);
            Assert.AreEqual("qwen-coder-gguf", model.ModelId);
            Assert.AreEqual("localhost:8080", model.Host);
            Assert.AreEqual(ModelLocation.Local, model.Location);
        }

        [TestMethod]
        public void GetModel_ClaudeCli_IsCloudWithNoHost()
        {
            // Arrange
            var sut = Build(new Config { Provider = "claude-cli", ClaudeCli = new ClaudeCliSettings { Model = "sonnet" } });

            // Act
            var model = sut.GetModel().Value;

            // Assert
            Assert.AreEqual("claude-cli", model.Provider);
            Assert.AreEqual("sonnet", model.ModelId);
            Assert.IsNull(model.Host);
            Assert.AreEqual(ModelLocation.Cloud, model.Location);
        }

        [TestMethod]
        public void GetModel_UnknownProviderName_IsAnthropicLikeTheDiSelection()
        {
            // Arrange
            var sut = Build(new Config { Provider = "something-else" });

            // Act
            var model = sut.GetModel().Value;

            // Assert
            Assert.AreEqual("anthropic", model.Provider);
        }

        [TestMethod]
        public void GetModel_FallbackChain_WinsOverProviderAndNamesTheBackup()
        {
            // Arrange — duplicates and blanks collapse exactly as AddFallbackGateway does.
            var sut = Build(new Config
            {
                Provider = "llamacpp",
                FallbackChain = [" Ollama ", "", "ollama", "anthropic", "claude-cli"],
                Ollama = new OllamaSettings { BaseUrl = "http://localhost:11434", Model = "qwen3:8b" },
            });

            // Act
            var model = sut.GetModel().Value;

            // Assert
            Assert.AreEqual("ollama", model.Provider);
            Assert.AreEqual("qwen3:8b", model.ModelId);
            Assert.AreEqual(ModelLocation.Local, model.Location);
            Assert.IsNotNull(model.Fallback);
            Assert.AreEqual("anthropic", model.Fallback.Provider);
            Assert.AreEqual("claude-sonnet-4-6", model.Fallback.ModelId);
            Assert.AreEqual("api.anthropic.com", model.Fallback.Host);
            Assert.AreEqual(ModelLocation.Cloud, model.Fallback.Location);
        }

        [TestMethod]
        public void GetModel_SingleEntryChain_HasNoFallback()
        {
            // Arrange
            var sut = Build(new Config { FallbackChain = ["claude-cli"] });

            // Act
            var model = sut.GetModel().Value;

            // Assert
            Assert.AreEqual("claude-cli", model.Provider);
            Assert.IsNull(model.Fallback);
        }

        [TestMethod]
        public void GetModel_EscalationEnabled_ReportsTheDelegatesModel()
        {
            // Arrange
            var sut = Build(new Config
            {
                Escalation = new EscalationSettings { Enabled = true },
                Delegate = new ClaudeCliDelegateSettings { Model = "opus" },
            });

            // Act
            var escalation = sut.GetModel().Value.Escalation;

            // Assert
            Assert.IsTrue(escalation.Enabled);
            Assert.AreEqual("claude-cli", escalation.Provider);
            Assert.AreEqual("opus", escalation.ModelId);
        }

        // AB#823: the model the delegate runs, so DelegateModel wins over the delegate's own.
        [TestMethod]
        public void GetModel_DelegateModelSet_ReportsIt()
        {
            // Arrange
            var sut = Build(new Config
            {
                Escalation = new EscalationSettings { Enabled = true, DelegateModel = "sonnet" },
                Delegate = new ClaudeCliDelegateSettings { Model = "opus" },
            });

            // Act
            var escalation = sut.GetModel().Value.Escalation;

            // Assert
            Assert.AreEqual("sonnet", escalation.ModelId);
        }

        [TestMethod]
        public void GetModel_EscalationDefault_IsDisabledWithTheSubscriptionModel()
        {
            // Arrange
            var sut = Build(new Config());

            // Act
            var escalation = sut.GetModel().Value.Escalation;

            // Assert
            Assert.IsFalse(escalation.Enabled);
            Assert.AreEqual("claude-cli", escalation.Provider);
            Assert.IsNull(escalation.ModelId);
        }

        [TestMethod]
        public void GetModel_CredentialedBaseUrls_NeverLeakIntoTheResponse()
        {
            // Arrange
            var sut = Build(new Config
            {
                FallbackChain = ["ollama", "llamacpp"],
                Ollama = new OllamaSettings { BaseUrl = "http://admin:hunter2@gpu-box:11434/api?key=SECRETKEY", Model = "qwen3:8b" },
                LlamaCpp = new LlamaCppSettings { BaseUrl = "https://bob:pa55word@llama.example:8443/v1?api_key=SECRETKEY2" },
            });

            // Act
            var json = JsonSerializer.Serialize(sut.GetModel().Value);

            // Assert
            Assert.AreEqual("gpu-box:11434", sut.GetModel().Value.Host);
            Assert.AreEqual("llama.example:8443", sut.GetModel().Value.Fallback.Host);
            foreach (var secret in new[] { "hunter2", "admin", "SECRETKEY", "pa55word", "bob" })
            {
                Assert.IsFalse(json.Contains(secret, StringComparison.Ordinal), $"'{secret}' leaked: {json}");
            }
        }

        private static SystemFacade Build(Config config)
        {
            var resilience = new GatewayResilienceOptions { FallbackChain = config.FallbackChain };
            return new SystemFacade(
                Options.Create(new ModelGatewayOptions { Provider = config.Provider }),
                Options.Create(resilience),
                Options.Create(config.Ollama),
                Options.Create(config.LlamaCpp),
                Options.Create(config.ClaudeCli),
                Options.Create(config.Delegate),
                Options.Create(config.Escalation),
                new ModelPricingTable(),
                new HostStartTime(TimeProvider.System),
                Options.Create(new ContractBudgetOptions()),
                new InMemoryRunIndex(TimeProvider.System));
        }

        private sealed class Config
        {
            public string Provider { get; init; } = "anthropic";

            public string[] FallbackChain { get; init; } = [];

            public OllamaSettings Ollama { get; init; } = new();

            public LlamaCppSettings LlamaCpp { get; init; } = new();

            public ClaudeCliSettings ClaudeCli { get; init; } = new();

            public ClaudeCliDelegateSettings Delegate { get; init; } = new();

            public EscalationSettings Escalation { get; init; } = new();
        }
    }
}
