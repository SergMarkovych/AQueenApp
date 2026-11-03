using AQueen.App.BackgroundTasks;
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
    // AB#825: Startup reads the host's configuration, so a test host's
    // ConnectionStrings:Default override reaches the DbContext and two hosts
    // never share a database.
    [TestClass]
    public class HostConfigurationIsolationTests
    {
        private string _dbPathA;
        private string _dbPathB;
        private WebApplicationFactory<AQueenApp.Program> _hostA;
        private WebApplicationFactory<AQueenApp.Program> _hostB;

        [TestInitialize]
        public void Setup()
        {
            _dbPathA = Path.Combine(Path.GetTempPath(), $"aqueen-hostcfg-a-{Guid.NewGuid():N}.db");
            _dbPathB = Path.Combine(Path.GetTempPath(), $"aqueen-hostcfg-b-{Guid.NewGuid():N}.db");
            _hostA = StartHost(_dbPathA);
            _hostB = StartHost(_dbPathB);
        }

        [TestCleanup]
        public void Cleanup()
        {
            _hostA?.Dispose();
            _hostB?.Dispose();

            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { _dbPathA, _dbPathB })
            {
                try
                {
                    if (path is not null && File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch (IOException)
                {
                    // Best-effort cleanup; a leaked temp db file is harmless.
                }
            }
        }

        [TestMethod]
        public void DbContext_UsesTheHostsConnectionStringOverride()
        {
            // Act
            var dataSourceA = DataSource(_hostA);
            var dataSourceB = DataSource(_hostB);

            // Assert
            Assert.AreEqual(Path.GetFullPath(_dbPathA), Path.GetFullPath(dataSourceA));
            Assert.AreEqual(Path.GetFullPath(_dbPathB), Path.GetFullPath(dataSourceB));
        }

        [TestMethod]
        public void RunRegisteredInOneHost_IsNotVisibleInTheOther()
        {
            // Arrange
            Migrate(_hostA);
            Migrate(_hostB);

            // Act
            var registered = _hostA.Services.GetRequiredService<IRunIndex>().Register("isolation goal", "wd");

            // Assert
            Assert.IsNotNull(_hostA.Services.GetRequiredService<IRunIndex>().Get(registered.RunId));
            Assert.IsNull(_hostB.Services.GetRequiredService<IRunIndex>().Get(registered.RunId));
        }

        private static WebApplicationFactory<AQueenApp.Program> StartHost(string dbPath)
            => new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                {
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={dbPath}");
                    b.UseTestApiToken();
                    b.ConfigureTestServices(services =>
                    {
                        var executor = services.Single(d =>
                            d.ServiceType == typeof(IHostedService)
                            && d.ImplementationType == typeof(RunExecutionService));
                        services.Remove(executor);
                    });
                });

        private static string DataSource(WebApplicationFactory<AQueenApp.Program> host)
        {
            using var context = host.Services.GetRequiredService<IDbContextFactory<AQueenContext>>().CreateDbContext();
            return context.Database.GetDbConnection().DataSource;
        }

        private static void Migrate(WebApplicationFactory<AQueenApp.Program> host)
        {
            using var context = host.Services.GetRequiredService<IDbContextFactory<AQueenContext>>().CreateDbContext();
            context.Database.Migrate();
        }
    }
}
