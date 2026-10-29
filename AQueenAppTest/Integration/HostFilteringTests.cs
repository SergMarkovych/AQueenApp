using System.Net;
using AQueen.App.Data;
using AQueen.Tests.TestBase;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#866 (ADR-0025 Phase 0): the unauthenticated dashboard and run API answer only loopback
    // Host headers, so a DNS-rebound page (evil.example resolving to 127.0.0.1) is not treated
    // as same-origin. Checked in every environment the app ships config for: the base
    // appsettings.json default must hold where no environment file overrides it.
    [TestClass]
    public class HostFilteringTests
    {
        private string _dbPath;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;

        private void Start(string environment)
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-hosts-{Guid.NewGuid():N}.db");

            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b => b
                    .UseEnvironment(environment)
                    .UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}")
                    .UseTestApiToken());

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        }

        [TestMethod]
        [DataRow("Production")]
        [DataRow("Development")]
        public async Task ForeignHostHeader_IsRejected(string environment)
        {
            // Arrange
            Start(environment);
            using var request = HealthRequest("evil.example");

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }

        [TestMethod]
        [DataRow("Production", "localhost:5000")]
        [DataRow("Production", "127.0.0.1:5000")]
        [DataRow("Production", "[::1]:5000")]
        [DataRow("Development", "localhost:5000")]
        public async Task LoopbackHostHeader_IsServed(string environment, string host)
        {
            // Arrange
            Start(environment);
            using var request = HealthRequest(host);

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();
            SqliteConnection.ClearAllPools();
            try { File.Delete(_dbPath); } catch (IOException) { }
        }

        private static HttpRequestMessage HealthRequest(string host)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/health", UriKind.Relative));
            request.Headers.Host = host;
            return request;
        }
    }
}
