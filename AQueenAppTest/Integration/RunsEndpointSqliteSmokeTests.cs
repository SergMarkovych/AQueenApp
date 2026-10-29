using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Tests.TestBase;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // End-to-end backstop for AB#539: the literal "GET /api/runs throws on real
    // SQLite" reproduction through the full HTTP stack (controller -> RunFacade ->
    // EfRunIndex -> real SQLite). WebApplicationFactory keeps the production DI
    // graph intact (ValidateOnBuild=true); only the connection string is overridden
    // so the host writes to a throwaway temp db file instead of aqueen.db.
    [TestClass]
    public class RunsEndpointSqliteSmokeTests
    {
        private string _dbPath;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;
        private string _seededRunId;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-smoke-{Guid.NewGuid():N}.db");

            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}").UseTestApiToken());

            // WebApplicationFactory never runs Program.Main, so the startup
            // Database.Migrate() does not fire — apply the schema ourselves.
            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            // Seed one run directly through IRunIndex, bypassing POST + background
            // execution; we only need a row to read back through GET /api/runs.
            var index = _factory.Services.GetRequiredService<IRunIndex>();
            _seededRunId = index.Register("smoke goal", "wd").RunId;

            _client = _factory.CreateClient().WithApiToken();
        }

        [TestMethod]
        public async Task GetRuns_OverRealSqlite_Returns200AndContainsSeededRun()
        {
            var response = await _client.GetAsync(new Uri("/api/runs", UriKind.Relative));

            Assert.IsTrue(
                response.IsSuccessStatusCode,
                $"GET /api/runs must succeed against real SQLite; got {(int)response.StatusCode}.");

            var body = await response.Content.ReadAsStringAsync();
            StringAssert.Contains(
                body,
                _seededRunId,
                "Response must contain the seeded run id, proving the read path translated on real SQLite.");
        }

        // AB#744: the inbound ChannelId persisted at Register survives a real-SQLite
        // round-trip, so a run resumed after a restart can rebind to it exactly.
        [TestMethod]
        public void Register_WithChannelId_PersistsAndReadsBackOverRealSqlite()
        {
            var index = _factory.Services.GetRequiredService<IRunIndex>();

            var registered = index.Register("channel goal", "wd", channelId: "comms");
            var readBack = index.Get(registered.RunId);

            Assert.IsNotNull(readBack, "The registered run must be readable back from SQLite.");
            Assert.AreEqual("comms", readBack.ChannelId, "The persisted ChannelId must survive the SQLite round-trip.");
        }

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();

            // Release the SQLite file handles before deleting the temp db.
            SqliteConnection.ClearAllPools();
            try
            {
                if (_dbPath is not null && File.Exists(_dbPath))
                {
                    File.Delete(_dbPath);
                }
            }
            catch
            {
                // Best-effort cleanup; a leaked temp db file is harmless.
            }
        }
    }
}
