using System.Net;
using System.Text.Json;
using AQueen.App.Business.SystemModel;
using AQueen.App.Data;
using AQueen.Helper;
using AQueen.Messages;
using AQueen.Types.Configurations;
using AQueen.Tests.TestBase;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#822: GET /api/system/model through the real HTTP stack and production DI
    // graph — 200, the snake_case location enum, the typed SystemHelper, and no
    // secret (the Anthropic key, URL credentials) anywhere in the body.
    [TestClass]
    public class SystemModelEndpointTests
    {
        private const string ApiKeyVariable = "ANTHROPIC_API_KEY";
        private const string ApiKeySentinel = "sk-ant-AB822-sentinel-never-served";

        private string _dbPath;
        private string _previousApiKey;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;

        [TestInitialize]
        public void Setup()
        {
            _previousApiKey = Environment.GetEnvironmentVariable(ApiKeyVariable);
            Environment.SetEnvironmentVariable(ApiKeyVariable, ApiKeySentinel);
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-sysmodel-{Guid.NewGuid():N}.db");

            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                {
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}");
                    b.UseTestApiToken();
                    // Startup binds options from its own appsettings-based configuration,
                    // so the gateway settings are overridden on the bound options.
                    b.ConfigureTestServices(services =>
                    {
                        services.Configure<GatewayResilienceOptions>(o => o.FallbackChain = ["ollama", "anthropic"]);
                        services.Configure<OllamaSettings>(o =>
                        {
                            o.BaseUrl = "http://admin:hunter2@localhost:11434/?key=SECRETKEY";
                            o.Model = "qwen3:8b";
                        });
                    });
                });

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).WithApiToken();
        }

        [TestMethod]
        public async Task GetSystemModel_FallbackChain_Returns200WithSnakeCaseLocations()
        {
            // Act
            var response = await _client.GetAsync(new Uri("/api/system/model", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var root = body.RootElement;
            Assert.AreEqual("ollama", root.GetProperty("provider").GetString());
            Assert.AreEqual("qwen3:8b", root.GetProperty("modelId").GetString());
            Assert.AreEqual("localhost:11434", root.GetProperty("host").GetString());
            Assert.AreEqual("local", root.GetProperty("location").GetString());
            Assert.AreEqual("anthropic", root.GetProperty("fallback").GetProperty("provider").GetString());
            Assert.AreEqual("cloud", root.GetProperty("fallback").GetProperty("location").GetString());
            Assert.AreEqual("claude-cli", root.GetProperty("escalation").GetProperty("provider").GetString());
        }

        [TestMethod]
        public async Task GetSystemModel_CarriesTheHostStartTime()
        {
            // Arrange
            var started = _factory.Services.GetRequiredService<IHostStartTime>().StartedAt;

            // Act
            using var body = JsonDocument.Parse(await _client.GetStringAsync(new Uri("/api/system/model", UriKind.Relative)));

            // Assert
            var served = body.RootElement.GetProperty("hostStartedAt").GetDateTimeOffset();
            Assert.AreEqual(started, served);
            Assert.IsTrue(served <= DateTimeOffset.UtcNow, $"started in the future: {served:O}");
        }

        [TestMethod]
        public async Task GetSystemModel_Body_CarriesNoSecret()
        {
            // Act
            var body = await _client.GetStringAsync(new Uri("/api/system/model", UriKind.Relative));

            // Assert
            foreach (var secret in new[] { ApiKeySentinel, "hunter2", "admin", "SECRETKEY" })
            {
                Assert.IsFalse(body.Contains(secret, StringComparison.Ordinal), $"'{secret}' leaked: {body}");
            }
        }

        [TestMethod]
        public async Task SystemHelper_GetSystemModel_RoundTripsTheLocationEnum()
        {
            // Arrange
            var helper = new SystemHelper(_client);

            // Act
            var model = await helper.GetSystemModelAsync();

            // Assert
            Assert.AreEqual("ollama", model.Provider);
            Assert.AreEqual(ModelLocation.Local, model.Location);
            Assert.AreEqual(ModelLocation.Cloud, model.Fallback.Location);
        }

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();
            Environment.SetEnvironmentVariable(ApiKeyVariable, _previousApiKey);

            SqliteConnection.ClearAllPools();
            try
            {
                if (_dbPath is not null && File.Exists(_dbPath))
                {
                    File.Delete(_dbPath);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup; a leaked temp db file is harmless.
            }
        }
    }
}
