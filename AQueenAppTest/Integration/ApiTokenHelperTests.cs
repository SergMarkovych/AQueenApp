using System.Net;
using AQueen.App.Data;
using AQueen.App.Engine.ModelGateway;
using AQueen.Helper;
using AQueen.Tests.TestBase;
using AQueen.Types;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#862: AQueenHelper sends the API token. Its store reader decrypts what the host's
    // DPAPI store wrote (a temp directory, never the owner's real store), and a typed client
    // with AddAQueenApiToken() is let in while one without it is refused.
    [TestClass]
    public class ApiTokenHelperTests
    {
        private string _dbPath;
        private string _storeRoot;
        private WebApplicationFactory<AQueenApp.Program> _factory;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-apitoken-helper-{Guid.NewGuid():N}.db");
            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}").UseTestApiToken());
            using var context = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>().CreateDbContext();
            context.Database.Migrate();
        }

        [TestCleanup]
        public void Cleanup()
        {
            _factory?.Dispose();
            SqliteConnection.ClearAllPools();
            try { File.Delete(_dbPath); } catch (IOException) { }
            if (_storeRoot is not null)
            {
                try { Directory.Delete(_storeRoot, recursive: true); } catch (IOException) { }
            }
        }

        [TestMethod]
        public async Task StoreSource_ReadsTheTokenTheHostStoreWrote()
        {
            // Arrange
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("DPAPI is Windows-only.");
            }

            _storeRoot = Directory.CreateTempSubdirectory("aqueen-apitoken-store-").FullName;
            var directory = Path.Combine(_storeRoot, "secrets");
            await new DpapiHostSecretStore(directory).WriteAsync(ApiTokenContract.SecretName, ApiTokens.TestToken, CancellationToken.None);

            // Act
            var token = await new HostSecretStoreApiTokenSource(directory).GetTokenAsync(CancellationToken.None);

            // Assert
            Assert.AreEqual(ApiTokens.TestToken, token);
        }

        [TestMethod]
        public async Task StoreSource_NoSecret_ReturnsNull()
        {
            // Arrange
            _storeRoot = Directory.CreateTempSubdirectory("aqueen-apitoken-store-").FullName;

            // Act
            var token = await new HostSecretStoreApiTokenSource(Path.Combine(_storeRoot, "secrets")).GetTokenAsync(CancellationToken.None);

            // Assert
            Assert.IsNull(token);
        }

        [TestMethod]
        public async Task TypedClient_WithAddAQueenApiToken_IsLetIn()
        {
            // Arrange
            using var provider = HelperServices(withToken: true);
            var runs = provider.GetRequiredService<IRunHelper>();
            var projects = provider.GetRequiredService<IProjectHelper>();

            // Act
            var listed = await runs.GetRunsAsync();
            var listedProjects = await projects.GetProjectsAsync();

            // Assert
            Assert.IsNotNull(listed);
            Assert.IsNotNull(listedProjects);
        }

        [TestMethod]
        public async Task TypedClient_WithoutTheToken_Gets401()
        {
            // Arrange
            using var provider = HelperServices(withToken: false);
            var runs = provider.GetRequiredService<IRunHelper>();

            // Act
            var thrown = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => runs.GetRunsAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.Unauthorized, thrown.StatusCode);
        }

        private ServiceProvider HelperServices(bool withToken)
        {
            var services = new ServiceCollection();
            foreach (var builder in new[]
            {
                services.AddHttpClient<IRunHelper, RunHelper>(c => c.BaseAddress = _factory.Server.BaseAddress),
                services.AddHttpClient<IProjectHelper, ProjectHelper>(c => c.BaseAddress = _factory.Server.BaseAddress),
            })
            {
                builder.ConfigurePrimaryHttpMessageHandler(() => _factory.Server.CreateHandler());
                if (withToken)
                {
                    builder.AddAQueenApiToken(new FixedTokenSource(ApiTokens.TestToken));
                }
            }

            return services.BuildServiceProvider();
        }

        private sealed class FixedTokenSource(string token) : IApiTokenSource
        {
            public Task<string> GetTokenAsync(CancellationToken ct) => Task.FromResult(token);
        }
    }
}
