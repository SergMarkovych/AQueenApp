using System.Net;
using AQueen.App.Data;
using AQueen.Tests.TestBase;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#805/#806: the unauthenticated run API refuses state-changing requests a
    // browser marks as coming from another site (Sec-Fetch-Site), so a page on another
    // origin cannot cancel/answer/start runs from the owner's browser. Header-less
    // clients (curl, Comms) are unaffected. Real HTTP stack, same host setup as
    // WebUiSmokeTests; an unknown-run cancel is the probe (404 = reached the controller).
    [TestClass]
    public class CrossSiteApiRequestGuardTests
    {
        private const string UnknownRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-xsite-{Guid.NewGuid():N}.db");

            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}").UseTestApiToken());

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).WithApiToken();
        }

        [TestMethod]
        [DataRow("cross-site")]
        [DataRow("same-site")]
        public async Task PostApi_FromAnotherSite_Returns403(string secFetchSite)
        {
            // Arrange
            using var request = CancelRequest();
            request.Headers.Add("Sec-Fetch-Site", secFetchSite);

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        }

        [TestMethod]
        [DataRow("same-origin")]
        [DataRow("none")]
        public async Task PostApi_SameOriginOrUserInitiated_ReachesTheController(string secFetchSite)
        {
            // Arrange
            using var request = CancelRequest();
            request.Headers.Add("Sec-Fetch-Site", secFetchSite);

            // Act
            using var response = await _client.SendAsync(request);

            // Assert — the controller's own 404 for the unknown run, not the guard's 403.
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task PostApi_WithoutSecFetchSite_ReachesTheController()
        {
            // Arrange — a non-browser client (curl, Comms) sends no fetch metadata.
            using var request = CancelRequest();

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        private static HttpRequestMessage CancelRequest()
            => new(HttpMethod.Post, new Uri($"/api/runs/{UnknownRunId}/cancel", UriKind.Relative));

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
    }
}
