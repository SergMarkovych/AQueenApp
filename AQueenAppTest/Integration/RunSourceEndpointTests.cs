using System.Net.Http.Json;
using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Tests.TestBase;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#836: a run records where it was started from. The server decides it from the
    // entry point: the same-origin dashboard, any other HTTP caller, or the Telegram inbox.
    // Real HTTP stack + production DI graph on a throwaway SQLite file; the executor is
    // removed so a registered run stays Pending and never reaches a model.
    [TestClass]
    public class RunSourceEndpointTests
    {
        private string _dbPath;
        private string _workingDir;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-source-{Guid.NewGuid():N}.db");
            _workingDir = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-source-wd-").FullName);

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
        public async Task PostRun_FromTheSameOriginDashboard_RecordsDashboard()
        {
            // Arrange
            using var request = StartRequest();
            request.Headers.Add("Sec-Fetch-Site", "same-origin");

            // Act
            var runId = await PostAsync(request);

            // Assert
            Assert.AreEqual(RunSource.Dashboard, Index.Get(runId).Source);
            Assert.AreEqual("dashboard", await WireSourceAsync(runId));
        }

        [TestMethod]
        public async Task PostRun_WithoutABrowserFetchHeader_RecordsApi()
        {
            // Arrange
            using var request = StartRequest();

            // Act
            var runId = await PostAsync(request);

            // Assert
            Assert.AreEqual(RunSource.Api, Index.Get(runId).Source);
            Assert.AreEqual("api", await WireSourceAsync(runId));
        }

        [TestMethod]
        public async Task InboxGoal_StartsARun_RecordsTelegramAndItsChat()
        {
            // Arrange
            using var scope = _factory.Services.CreateScope();
            var starter = new RunFacadeInboxRunStarter(
                scope.ServiceProvider.GetRequiredService<IRunFacade>(),
                Options.Create(new InboxConsumerOptions()),
                NullLogger<RunFacadeInboxRunStarter>.Instance);

            // Act
            var started = await starter.StartAsync("telegram goal", _workingDir, "-1001234567890", inboxMessageId: null, CancellationToken.None);

            // Assert
            Assert.IsTrue(started.IsSuccess, started.Error?.Message);
            Assert.AreEqual(RunSource.Telegram, Index.Get(started.Value).Source);
            using var run = await GetRunJsonAsync(started.Value);
            Assert.AreEqual("telegram", run.RootElement.GetProperty("source").GetString());
            Assert.AreEqual("-1001234567890", run.RootElement.GetProperty("channelId").GetString());
        }

        [TestMethod]
        public async Task GetRun_RecordedBeforeTheSourceExisted_OmitsSourceAndChannel()
        {
            // Arrange — a legacy row: registered with no source and no chat.
            var runId = Index.Register("legacy goal", _workingDir).RunId;

            // Act
            using var run = await GetRunJsonAsync(runId);

            // Assert
            Assert.IsFalse(run.RootElement.TryGetProperty("source", out _), "a null source must be omitted");
            Assert.IsFalse(run.RootElement.TryGetProperty("channelId", out _), "a null chat must be omitted");
        }

        [TestMethod]
        public async Task GetRuns_ListsTheSourceOnEveryRow()
        {
            // Arrange
            using var request = StartRequest();
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            var runId = await PostAsync(request);

            // Act
            var runs = await _client.GetFromJsonAsync<List<RunMessage>>(new Uri("/api/runs", UriKind.Relative));

            // Assert
            Assert.AreEqual(RunSource.Dashboard, runs.Single(r => r.RunId == runId).Source);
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
            catch (IOException)
            {
                // Best-effort cleanup; a leaked temp file is harmless.
            }
        }

        private IRunIndex Index => _factory.Services.GetRequiredService<IRunIndex>();

        private HttpRequestMessage StartRequest() => new(HttpMethod.Post, new Uri("/api/runs", UriKind.Relative))
        {
            Content = JsonContent.Create(new { goal = "goal", workingDir = _workingDir }),
        };

        private async Task<string> PostAsync(HttpRequestMessage request)
        {
            using var response = await _client.SendAsync(request);
            Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var accepted = await response.Content.ReadFromJsonAsync<RunAcceptedMessage>();
            return accepted.RunId;
        }

        private async Task<JsonDocument> GetRunJsonAsync(string runId)
            => JsonDocument.Parse(await _client.GetStringAsync(new Uri($"/api/runs/{runId}", UriKind.Relative)));

        private async Task<string> WireSourceAsync(string runId)
        {
            using var run = await GetRunJsonAsync(runId);
            return run.RootElement.GetProperty("source").GetString();
        }
    }
}
