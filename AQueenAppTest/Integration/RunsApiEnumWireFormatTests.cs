using System.Net;
using System.Text;
using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Dto;
using AQueen.Helper;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Tests.TestBase;
using MvcJsonOptions = Microsoft.AspNetCore.Mvc.JsonOptions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#808: the run API's enum wire format is each enum's type-level [JsonConverter]
    // (snake_case for RunMode / ActionKind), the same one AQueenJson and the typed
    // RunHelper use. A global camelCase converter in Startup used to override it, so the
    // API rejected the Helper's "a_prime". Real HTTP stack + production DI graph; the
    // run executor is removed so a registered run stays Pending and never reaches a model.
    [TestClass]
    public class RunsApiEnumWireFormatTests
    {
        private string _dbPath;
        private string _workingDir;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-enumwire-{Guid.NewGuid():N}.db");
            _workingDir = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-enumwire-wd-").FullName);

            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                {
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}");
                    b.UseTestApiToken();
                    b.ConfigureTestServices(services =>
                    {
                        var executor = services.Single(d =>
                            d.ServiceType == typeof(IHostedService)
                            && d.ImplementationType == typeof(RunExecutionService));
                        services.Remove(executor);
                    });
                });

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient().WithApiToken();
        }

        [TestMethod]
        public async Task PostRun_WithSnakeCaseAPrime_RegistersAPrimeRun()
        {
            // Arrange
            using var content = RunRequestJson("a_prime");

            // Act
            using var response = await _client.PostAsync(new Uri("/api/runs", UriKind.Relative), content);
            var runId = await ReadRunIdAsync(response);

            // Assert
            Assert.AreEqual(RunMode.APrime, _factory.Services.GetRequiredService<IRunIndex>().Get(runId).Mode);
        }

        [TestMethod]
        public async Task GetRun_ForAPrimeRun_WritesModeAsSnakeCase()
        {
            // Arrange
            using var content = RunRequestJson("a_prime");
            using var posted = await _client.PostAsync(new Uri("/api/runs", UriKind.Relative), content);
            var runId = await ReadRunIdAsync(posted);

            // Act
            var body = await _client.GetStringAsync(new Uri($"/api/runs/{runId}", UriKind.Relative));

            // Assert
            using var document = JsonDocument.Parse(body);
            Assert.AreEqual("a_prime", document.RootElement.GetProperty("mode").GetString());
        }

        [TestMethod]
        public async Task PostRun_WithUndefinedIntegerRunMode_Returns400()
        {
            // Arrange
            using var content = RunRequestJson(99);

            // Act
            using var response = await _client.PostAsync(new Uri("/api/runs", UriKind.Relative), content);

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }

        [TestMethod]
        public async Task PostRun_WithDefinedIntegerRunMode_RegistersThatMode()
        {
            // Arrange
            using var content = RunRequestJson((int)RunMode.APrime);

            // Act
            using var response = await _client.PostAsync(new Uri("/api/runs", UriKind.Relative), content);
            var runId = await ReadRunIdAsync(response);

            // Assert
            Assert.AreEqual(RunMode.APrime, _factory.Services.GetRequiredService<IRunIndex>().Get(runId).Mode);
        }

        [TestMethod]
        public async Task RunHelper_StartAPrimeRun_IsAcceptedAndReadBackAsAPrime()
        {
            // Arrange
            var helper = new RunHelper(_client);
            var request = new RunRequestDto { Goal = "goal", WorkingDir = _workingDir, RunMode = RunMode.APrime };

            // Act
            var accepted = await helper.StartRunAsync(request);
            var run = await helper.GetRunAsync(accepted.RunId);

            // Assert
            Assert.AreEqual(RunMode.APrime, run.Mode);
        }

        [TestMethod]
        public async Task RunHelperRequestBody_ForAPrime_DeserializesWithTheApiJsonOptions()
        {
            // Arrange
            using var handler = new CapturingHandler();
            using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var helper = new RunHelper(httpClient);
            var apiOptions = _factory.Services.GetRequiredService<IOptions<MvcJsonOptions>>().Value.JsonSerializerOptions;

            // Act
            await helper.StartRunAsync(new RunRequestDto { Goal = "goal", WorkingDir = _workingDir, RunMode = RunMode.APrime });
            var bound = JsonSerializer.Deserialize<RunRequestDto>(handler.LastRequestBody, apiOptions);

            // Assert
            Assert.AreEqual(RunMode.APrime, bound.RunMode);
        }

        [TestMethod]
        public void ApiJsonOptions_LedgerEntry_WritesActionKindAsSnakeCase()
        {
            // Arrange
            var apiOptions = _factory.Services.GetRequiredService<IOptions<MvcJsonOptions>>().Value.JsonSerializerOptions;
            var entry = LedgerEntry(ActionKind.ReadFile);

            // Act
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(entry, apiOptions));

            // Assert
            Assert.AreEqual(
                "read_file",
                document.RootElement.GetProperty("chosenAction").GetProperty("kind").GetString());
        }

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();

            SqliteConnection.ClearAllPools();
            try
            {
                if (_dbPath is not null && File.Exists(_dbPath))
                {
                    File.Delete(_dbPath);
                }

                if (_workingDir is not null && Directory.Exists(_workingDir))
                {
                    Directory.Delete(_workingDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup; a leaked temp file is harmless.
            }
        }

        private StringContent RunRequestJson(object runMode) => new(
            JsonSerializer.Serialize(new { goal = "goal", workingDir = _workingDir, runMode }),
            Encoding.UTF8,
            "application/json");

        private static async Task<string> ReadRunIdAsync(HttpResponseMessage response)
        {
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return document.RootElement.GetProperty("runId").GetString();
        }

        private static ExecutionLedgerEntry LedgerEntry(ActionKind kind)
        {
            var empty = JsonDocument.Parse("{}").RootElement;
            return new ExecutionLedgerEntry(
                Ulid.New(),
                Ulid.New(),
                Ulid.New(),
                Ulid.New(),
                1,
                "actor",
                new Observation("schema", empty),
                new Interpretation("summary", []),
                new AgentAction(kind, empty),
                [],
                new Expectation("expected", empty),
                new ActionResult(ActionResultStatus.Ok, empty, null, 1),
                new Verification(VerificationStatus.Pass, "details", []),
                1m,
                new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
                DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch);
        }

        private sealed class CapturingHandler : HttpMessageHandler
        {
            public string LastRequestBody { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent(
                        "{\"runId\":\"run-1\",\"status\":\"pending\"}", Encoding.UTF8, "application/json"),
                };
            }
        }
    }
}
