using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AQueen.App.Business.Run;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Helper;
using AQueen.Messages;
using AQueen.Tests.Business.Run;
using AQueen.Tests.TestBase;
using AQueen.Types.Ids;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // ADR-0025 Ship through the real HTTP stack and DI graph: POST keep / discard, GET ship,
    // the 409 refusal mapping, the ship state on GET /api/runs/{id} over real SQLite (the new
    // migration), and the cross-site guard in front of both POSTs.
    [TestClass]
    public class RunShipEndpointTests
    {
        private const string UnknownRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;
        private ShipTestRepo _repo;
        private readonly List<string> _runDirectories = [];

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-ship-{Guid.NewGuid():N}.db");
            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b => b
                    .UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}")
                    .UseTestApiToken()
                    .ConfigureTestServices(services => services.AddSingleton(SignedRunStores.LedgerSigner())));

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).WithApiToken();
            _repo = new ShipTestRepo();
            _repo.Write("src/a.txt", "a\n");
        }

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();
            _repo?.Dispose();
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

        [TestMethod]
        public async Task PostKeep_ThroughTheHelper_ReturnsTheBranch_AndTheRunShowsIt()
        {
            // Arrange
            _repo.Init();
            var runId = await FinishedRunAsync().ConfigureAwait(false);
            var helper = new RunHelper(_client);

            // Act
            var kept = await helper.KeepRunAsync(runId).ConfigureAwait(false);
            var run = await helper.GetRunAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(ShipState.Kept, kept.State);
            Assert.AreEqual("aqueen/fix-a", kept.Branch);
            Assert.AreEqual($"git push -u origin {kept.Branch}", kept.PushCommand);
            Assert.AreEqual(ShipState.Kept, run.ShipState);
            Assert.AreEqual(kept.Branch, run.ShipBranch);
            Assert.AreEqual("main", run.ShipBaseBranch);
        }

        [TestMethod]
        public async Task PostKeep_Refused_Returns409WithThePlainReason()
        {
            // Arrange — not a git repository.
            var runId = await FinishedRunAsync().ConfigureAwait(false);

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri($"/api/runs/{runId}/keep", UriKind.Relative), new { confirm = false });
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            Assert.AreEqual(RunErrorCodes.ShipNotGitRepo, body.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public async Task PostDiscard_WithoutABody_RestoresTheFiles()
        {
            // Arrange
            var runId = await FinishedRunAsync().ConfigureAwait(false);

            // Act
            using var response = await _client.PostAsync(new Uri($"/api/runs/{runId}/discard", UriKind.Relative), content: null);

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.AreEqual("a\n", _repo.Read("src/a.txt"));
        }

        [TestMethod]
        [DataRow("keep")]
        [DataRow("discard")]
        [DataRow("ship")]
        public async Task ShipEndpoints_UnknownRun_Return404(string action)
        {
            // Act
            using var response = action == "ship"
                ? await _client.GetAsync(new Uri($"/api/runs/{UnknownRunId}/ship", UriKind.Relative))
                : await _client.PostAsync(new Uri($"/api/runs/{UnknownRunId}/{action}", UriKind.Relative), content: null);

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task GetShip_ListsTheTasksFiles()
        {
            // Arrange
            var runId = await FinishedRunAsync().ConfigureAwait(false);

            // Act
            var ship = await new RunHelper(_client).GetShipAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsNull(ship.State);
            Assert.AreEqual("src/a.txt", ship.Files.Single().Path);
            Assert.AreEqual(ShipFileKind.Changed, ship.Files.Single().Kind);
        }

        // AB#805/#806: a page on another site cannot drive Keep or Discard from the owner's
        // browser. The guard refuses before the controller, so the folder is left as it was.
        [TestMethod]
        [DataRow("keep")]
        [DataRow("discard")]
        public async Task PostShip_FromAnotherSite_Returns403_AndChangesNothing(string action)
        {
            // Arrange
            _repo.Init();
            var runId = await FinishedRunAsync().ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/runs/{runId}/{action}", UriKind.Relative))
            {
                Content = JsonContent.Create(new { confirm = true }),
            };
            request.Headers.Add("Sec-Fetch-Site", "cross-site");

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.AreEqual("main", _repo.GitOut("symbolic-ref", "--short", "HEAD"));
            Assert.AreEqual("a fixed\n", _repo.Read("src/a.txt"));
            Assert.IsNull(_factory.Services.GetRequiredService<IRunIndex>().Get(runId).Ship);
        }

        private async Task<string> FinishedRunAsync()
        {
            var store = _factory.Services.GetRequiredService<RunStore>();
            var runId = await _repo.FinishedRunAsync(_factory.Services.GetRequiredService<IRunIndex>(), store, "Fix a", ("src/a.txt", "a fixed\n")).ConfigureAwait(false);
            _runDirectories.Add(store.RunDirectory(Ulid.Parse(runId)));
            return runId;
        }
    }
}
