using System.Net;
using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Helper;
using AQueen.Types.Acceptance;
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
    // AB#839: GET /api/runs carries a run's stored acceptance summary (verdict snake_case,
    // reason, evidencePresent), omits the three fields for a run without one, and filters
    // on ?verdict=. Real HTTP stack + production DI graph with the executor removed, so
    // registered runs stay Pending. The host may share its database with other test hosts,
    // so assertions are about this test's runs only.
    [TestClass]
    public class RunVerdictEndpointTests
    {
        private string _dbPath;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-verdict-{Guid.NewGuid():N}.db");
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
            }
            catch (IOException)
            {
                // Best-effort cleanup; a leaked temp db file is harmless.
            }
        }

        [TestMethod]
        public async Task GetRuns_RunWithAStoredVerdict_CarriesTheSummary()
        {
            // Arrange
            var runId = Index.Register("judged", "wd").RunId;
            Index.RecordAcceptance(runId, new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, false));

            // Act
            using var list = await GetJsonAsync("/api/runs");
            using var single = await GetJsonAsync($"/api/runs/{runId}");

            // Assert
            foreach (var run in new[] { RowOf(list, runId), single.RootElement })
            {
                Assert.AreEqual("review_queue", run.GetProperty("verdict").GetString());
                Assert.AreEqual(RunAcceptanceReasons.AuditFinding, run.GetProperty("verdictReason").GetString());
                Assert.IsFalse(run.GetProperty("evidencePresent").GetBoolean());
            }
        }

        [TestMethod]
        public async Task GetRuns_RunWithoutAVerdict_OmitsTheSummary()
        {
            // Arrange
            var runId = Index.Register("legacy", "wd").RunId;

            // Act
            using var list = await GetJsonAsync("/api/runs");

            // Assert
            var run = RowOf(list, runId);
            Assert.IsFalse(run.TryGetProperty("verdict", out _), "a null verdict must be omitted");
            Assert.IsFalse(run.TryGetProperty("verdictReason", out _), "a null reason must be omitted");
            Assert.IsFalse(run.TryGetProperty("evidencePresent", out _), "a null evidencePresent must be omitted");
        }

        [TestMethod]
        public async Task GetRuns_VerdictFilter_KeepsOnlyRunsWithThatVerdict()
        {
            // Arrange
            var accepted = Index.Register("accepted", "wd").RunId;
            Index.RecordAcceptance(accepted, new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true));
            var rejected = Index.Register("rejected", "wd").RunId;
            Index.RecordAcceptance(rejected, new RunAcceptanceSummary(AcceptanceVerdict.Rejected, RunAcceptanceReasons.NoChanges, false));
            var unjudged = Index.Register("unjudged", "wd").RunId;

            // Act
            using var onlyAccepted = await GetJsonAsync("/api/runs?verdict=accepted");
            using var onlyRejected = await GetJsonAsync("/api/runs?verdict=rejected");
            using var all = await GetJsonAsync("/api/runs");

            // Assert
            CollectionAssert.Contains(IdsOf(onlyAccepted), accepted);
            CollectionAssert.DoesNotContain(IdsOf(onlyAccepted), rejected);
            CollectionAssert.DoesNotContain(IdsOf(onlyAccepted), unjudged);
            Assert.IsTrue(VerdictsOf(onlyAccepted).All(v => v == "accepted"), onlyAccepted.RootElement.GetRawText());
            CollectionAssert.Contains(IdsOf(onlyRejected), rejected);
            CollectionAssert.DoesNotContain(IdsOf(onlyRejected), accepted);
            Assert.IsTrue(VerdictsOf(onlyRejected).All(v => v == "rejected"), onlyRejected.RootElement.GetRawText());
            CollectionAssert.IsSubsetOf(new[] { accepted, rejected, unjudged }, IdsOf(all));
        }

        [TestMethod]
        public async Task GetRuns_VerdictFilter_IgnoresCase()
        {
            // Arrange
            var review = Index.Register("review", "wd").RunId;
            Index.RecordAcceptance(review, new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AttemptsExhausted, true));

            // Act
            using var list = await GetJsonAsync("/api/runs?verdict=Review_Queue");

            // Assert
            CollectionAssert.Contains(IdsOf(list), review);
            Assert.IsTrue(VerdictsOf(list).All(v => v == "review_queue"), list.RootElement.GetRawText());
        }

        [TestMethod]
        public async Task RunHelper_GetRunsWithAVerdict_KeepsOnlyThatVerdict()
        {
            // Arrange
            var review = Index.Register("review", "wd").RunId;
            Index.RecordAcceptance(review, new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, true));
            var accepted = Index.Register("accepted", "wd").RunId;
            Index.RecordAcceptance(accepted, new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true));
            var helper = new RunHelper(_client);

            // Act
            var runs = await helper.GetRunsAsync(projectId: null, activeOnly: false, verdict: AcceptanceVerdict.ReviewQueue);

            // Assert
            var ids = runs.Select(r => r.RunId).ToList();
            CollectionAssert.Contains(ids, review);
            CollectionAssert.DoesNotContain(ids, accepted);
            Assert.IsTrue(runs.All(r => r.Verdict == AcceptanceVerdict.ReviewQueue));
            Assert.AreEqual(RunAcceptanceReasons.AuditFinding, runs.Single(r => r.RunId == review).VerdictReason);
        }

        [TestMethod]
        public async Task GetRuns_UnknownVerdictFilter_Returns400()
        {
            // Act
            using var response = await _client.GetAsync(new Uri("/api/runs?verdict=nochange", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual("ERRRUN008", body.RootElement.GetProperty("code").GetString());
        }

        private IRunIndex Index => _factory.Services.GetRequiredService<IRunIndex>();

        private async Task<JsonDocument> GetJsonAsync(string path)
        {
            using var response = await _client.GetAsync(new Uri(path, UriKind.Relative));
            var body = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            return JsonDocument.Parse(body);
        }

        private static JsonElement RowOf(JsonDocument list, string runId)
            => list.RootElement.EnumerateArray().Single(r => r.GetProperty("runId").GetString() == runId);

        private static List<string> VerdictsOf(JsonDocument list)
            => list.RootElement.EnumerateArray().Select(r => r.GetProperty("verdict").GetString()).ToList();

        private static List<string> IdsOf(JsonDocument list)
            => list.RootElement.EnumerateArray().Select(r => r.GetProperty("runId").GetString()).ToList();
    }
}
