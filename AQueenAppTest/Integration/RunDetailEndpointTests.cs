using System.Net;
using System.Text.Json;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Helper;
using AQueen.Types.Ids;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#813: the run-detail endpoints through the real HTTP stack — status-code
    // mapping (200 / 204 / 404), the typed RunHelper client, and CompletedAt over
    // real SQLite. Same host setup as WebUiSmokeTests: production DI graph,
    // throwaway SQLite file.
    [TestClass]
    public class RunDetailEndpointTests
    {
        private const string UnknownRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;
        private readonly List<string> _runDirectories = [];

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-detail-{Guid.NewGuid():N}.db");

            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}"));

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        }

        [TestMethod]
        [DataRow("contract")]
        [DataRow("acceptance")]
        [DataRow("diff")]
        public async Task GetArtifact_NotWrittenYet_Returns204(string artifact)
        {
            // Arrange
            var runId = RegisterRun();

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/{artifact}", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        }

        [TestMethod]
        [DataRow("contract")]
        [DataRow("acceptance")]
        [DataRow("agents")]
        [DataRow("diff")]
        public async Task GetArtifact_UnknownRun_Returns404(string artifact)
        {
            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{UnknownRunId}/{artifact}", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task GetAgents_NoCallsYet_Returns200WithEmptyAgents()
        {
            // Arrange
            var runId = RegisterRun();

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/agents", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(0, body.RootElement.GetProperty("agents").GetArrayLength());
        }

        [TestMethod]
        public async Task GetAcceptance_Decision_SerializesEnumsAsSnakeCase()
        {
            // Arrange
            var runId = RegisterRun();
            CopyFixtureIntoRunDirectory(runId, "acceptance.json");

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/acceptance", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert — the type-level converters are the wire contract.
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var root = body.RootElement;
            Assert.AreEqual("accepted", root.GetProperty("verdict").GetString());
            Assert.AreEqual("emit_completed", root.GetProperty("nextAction").GetString());
            Assert.AreEqual("pass", root.GetProperty("gateL1").GetProperty("status").GetString());
            Assert.AreEqual("pass", root.GetProperty("gateL2").GetProperty("status").GetString());
        }

        [TestMethod]
        public async Task GetDiff_Snapshot_SerializesEntryStatusAsSnakeCase()
        {
            // Arrange — diff.json stores the status numerically; the API must not.
            var runId = RegisterRun();
            CopyFixtureIntoRunDirectory(runId, "diff.json");

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/diff", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("modified", body.RootElement.GetProperty("entries")[0].GetProperty("status").GetString());
        }

        [TestMethod]
        public async Task RunHelperGetContract_SealedContract_ReturnsTheProjection()
        {
            // Arrange
            var runId = RegisterRun();
            CopyFixtureIntoRunDirectory(runId, "contract.json");
            var helper = new RunHelper(_client);

            // Act
            var contract = await helper.GetContractAsync(runId);

            // Assert
            Assert.IsNotNull(contract);
            Assert.AreEqual(3, contract.Criteria.Count);
            Assert.AreEqual(TimeSpan.FromMinutes(15), contract.Timeout.Value);
            Assert.AreEqual("5.00", contract.CostBudget.Amount);
        }

        [TestMethod]
        public async Task RunHelperGetAcceptance_NoDecisionYet_ReturnsNull()
        {
            // Arrange
            var helper = new RunHelper(_client);
            var runId = RegisterRun();

            // Act
            var acceptance = await helper.GetAcceptanceAsync(runId);

            // Assert — 204 is "not yet", not an error.
            Assert.IsNull(acceptance);
        }

        [TestMethod]
        public async Task GetRun_TerminalRunOverRealSqlite_CarriesCompletedAt()
        {
            // Arrange
            var index = _factory.Services.GetRequiredService<IRunIndex>();
            var runId = index.Register("detail goal", "wd").RunId;
            index.Fail(runId, "boom");

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsTrue(body.RootElement.GetProperty("completedAt").TryGetDateTimeOffset(out _),
                "a terminal run must carry its persisted CompletedAt");
        }

        private string RegisterRun()
            => _factory.Services.GetRequiredService<IRunIndex>().Register("detail goal", "wd").RunId;

        private void CopyFixtureIntoRunDirectory(string runId, string fileName)
        {
            var dir = _factory.Services.GetRequiredService<RunStore>().RunDirectory(Ulid.Parse(runId));
            Directory.CreateDirectory(dir);
            _runDirectories.Add(dir);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RunDetail", fileName), Path.Combine(dir, fileName));
        }

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();

            foreach (var dir in _runDirectories)
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }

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
