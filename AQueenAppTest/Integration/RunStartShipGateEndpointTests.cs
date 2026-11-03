using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.Types.Configurations;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Tests.TestBase;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // ADR-0025 Ship: Keep commits the folder's working tree and Discard rewrites it, so a task
    // must not start in a folder while a Keep or Discard holds it. The executor is removed:
    // nothing here reaches a model.
    [TestClass]
    public class RunStartShipGateEndpointTests
    {
        private string _dbPath;
        private string _root;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-shipgate-{Guid.NewGuid():N}.db");
            _root = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-shipgate-root-").FullName);
            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                {
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}");
                    b.UseTestApiToken();
                    b.ConfigureTestServices(services =>
                    {
                        services.Remove(services.Single(d =>
                            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(RunExecutionService)));
                        services.PostConfigure<RunWorkspaceOptions>(o => o.AllowedWorkingRoots = [_root]);
                    });
                });

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).WithApiToken();
        }

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();
            SqliteConnection.ClearAllPools();
            try
            {
                File.Delete(_dbPath);
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }

        [TestMethod]
        public async Task StartRun_WhileShipHoldsTheFolder_Returns409_AndRegistersNothing()
        {
            // Arrange
            var gate = _factory.Services.GetRequiredService<IShipFolderGate>();
            using var held = await gate.EnterAsync(_root, CancellationToken.None);

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), new { goal = "Fix it", workingDir = _root });
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            StringAssert.Contains(body.RootElement.GetProperty("message").GetString(), "Keep or Discard");
            // AB#853: the host may share an aqueen.db with other tests; this test's folder is its own.
            Assert.AreEqual(0, _factory.Services.GetRequiredService<IRunIndex>().GetAll().Count(r => ShipFolderGate.SameFolder(r.WorkingDir, _root)));
        }

        [TestMethod]
        public async Task StartRun_WhenNoShipHoldsTheFolder_IsAccepted()
        {
            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), new { goal = "Fix it", workingDir = _root });

            // Assert
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        }
    }
}
