using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using AQueen.App.Data;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#862: the host creates its API token on first start, keeps it in the host secret store
    // (a fake one here), and reuses it after a restart; deleting the secret rotates it.
    [TestClass]
    public class ApiTokenPersistenceTests
    {
        private string _dbPath;

        [TestInitialize]
        public void Setup() => _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-apitoken-restart-{Guid.NewGuid():N}.db");

        [TestCleanup]
        public void Cleanup()
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(_dbPath); } catch (IOException) { }
        }

        [TestMethod]
        public async Task FirstStart_CreatesA32ByteBase64UrlToken_InTheStore()
        {
            // Arrange
            var store = new InMemoryHostSecretStore();

            // Act
            using (Start(store))
            {
            }

            var token = await store.ReadAsync(ApiTokenContract.SecretName, CancellationToken.None);

            // Assert
            Assert.IsNotNull(token, "the first host start must create the token");
            Assert.AreEqual(32, Base64Url.DecodeFromChars(token).Length);
        }

        [TestMethod]
        public async Task Restart_ReusesTheStoredToken()
        {
            // Arrange
            var store = new InMemoryHostSecretStore();
            using (Start(store))
            {
            }

            var first = await store.ReadAsync(ApiTokenContract.SecretName, CancellationToken.None);

            // Act
            using var restarted = Start(store);
            using var client = restarted.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/runs", UriKind.Relative));
            request.Headers.Authorization = new AuthenticationHeaderValue(ApiTokenContract.Scheme, first);
            using var response = await client.SendAsync(request);

            // Assert
            Assert.IsNotNull(first, "the first start must have stored a token");
            Assert.AreEqual(first, await store.ReadAsync(ApiTokenContract.SecretName, CancellationToken.None));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        [TestMethod]
        public async Task DeletedSecret_RotatesTheTokenOnTheNextStart()
        {
            // Arrange
            var store = new InMemoryHostSecretStore();
            using (Start(store))
            {
            }

            var first = await store.ReadAsync(ApiTokenContract.SecretName, CancellationToken.None);
            await store.RemoveAsync(ApiTokenContract.SecretName, CancellationToken.None);

            // Act
            using var restarted = Start(store);
            using var client = restarted.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/runs", UriKind.Relative));
            request.Headers.Authorization = new AuthenticationHeaderValue(ApiTokenContract.Scheme, first);
            using var response = await client.SendAsync(request);

            // Assert
            Assert.AreNotEqual(first, await store.ReadAsync(ApiTokenContract.SecretName, CancellationToken.None));
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // A non-loopback Host (App Service's own hostname) is never handed the token.
        [TestMethod]
        public async Task IndexPage_NonLoopbackHost_OmitsTheToken()
        {
            // Arrange
            using var factory = Start(
                new InMemoryHostSecretStore().With(ApiTokenContract.SecretName, ApiTokens.TestToken), allowedHost: "aqueen.azurewebsites.net");
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
            request.Headers.Host = "aqueen.azurewebsites.net";

            // Act
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsFalse(body.Contains(ApiTokens.TestToken, StringComparison.Ordinal), "a non-loopback Host must not get the token");
        }

        private WebApplicationFactory<AQueenApp.Program> Start(InMemoryHostSecretStore store, string allowedHost = null)
        {
            var factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                {
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}");
                    if (allowedHost is not null)
                    {
                        // As the App Service deploy does (AB#866): its own hostname is allowed too.
                        b.ConfigureTestServices(services => services.PostConfigure<HostFilteringOptions>(o => o.AllowedHosts = [allowedHost, "localhost"]));
                    }

                    b.UseTestApiToken(store);
                });

            // Building the server runs the hosted services, as a host start does.
            var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            return factory;
        }
    }
}
