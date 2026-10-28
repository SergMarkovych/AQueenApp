using AQueen.App.BackgroundTasks;
using AQueen.App.Data;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.TestBase;
using AQueen.Types;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#862: the host's API token never reaches an agent-run child. The host keeps it in
    // memory and the host-only store only; this pins that a variable carrying it (under its
    // own name or a host-configuration prefix) is withheld by every child scrub, and that a
    // real child started through the host's launcher sees neither the name nor the value.
    [TestClass]
    public class ApiTokenChildEnvironmentTests
    {
        [TestMethod]
        [DataRow(ApiTokenContract.SecretName)]
        [DataRow("DOTNET_" + ApiTokenContract.SecretName)]
        [DataRow("ASPNETCORE_" + ApiTokenContract.SecretName)]
        [DataRow("aqueen_api_token")]
        public void EveryChildScrub_WithholdsTheTokenName(string name)
        {
            // Assert — repo code / host git (allowlist), claude CLI (denylist), delegated CLI.
            Assert.IsFalse(ChildEnvironment.IsInherited(name), "repo-code children must not inherit it");
            Assert.IsTrue(ChildEnvironment.IsSecretForClaudeCli(name), "the claude CLI child must not inherit it");
            Assert.IsTrue(ClaudeCliProcess.IsSensitive(name), "a delegated CLI child must not inherit it");
        }

        [TestMethod]
        public async Task RealChild_StartedByTheHostLauncher_NeverSeesTheToken()
        {
            // Arrange
            var dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-apitoken-child-{Guid.NewGuid():N}.db");
            using var factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                {
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={dbPath}");
                    b.UseTestApiToken();
                    b.ConfigureTestServices(services => services.Remove(services.Single(d =>
                        d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(RunExecutionService))));
                });
            using (var context = factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>().CreateDbContext())
            {
                context.Database.Migrate();
            }

            var token = await factory.Services.GetRequiredService<IHostSecretStore>().ReadAsync(ApiTokenContract.SecretName, CancellationToken.None);
            var launcher = factory.Services.GetRequiredService<IProcessLauncher>();
            string[] planted = [ApiTokenContract.SecretName, "DOTNET_" + ApiTokenContract.SecretName];
            foreach (var name in planted)
            {
                System.Environment.SetEnvironmentVariable(name, token);
            }

            try
            {
                // Act
                var outcome = await launcher.RunAsync(
                    ProcessLaunch.ForCommand(OperatingSystem.IsWindows() ? "cmd /c set" : "env", Path.GetTempPath(), TimeSpan.FromSeconds(60)),
                    CancellationToken.None);

                // Assert
                Assert.AreEqual(0, outcome.ExitCode, outcome.Stderr);
                Assert.IsFalse(string.IsNullOrEmpty(token), "the host must have a token");
                Assert.IsFalse(outcome.Stdout.Contains(token, StringComparison.Ordinal), "the child saw the API token");
                Assert.IsFalse(outcome.Stdout.Contains(ApiTokenContract.SecretName, StringComparison.OrdinalIgnoreCase), "the child saw the token's name");
            }
            finally
            {
                foreach (var name in planted)
                {
                    System.Environment.SetEnvironmentVariable(name, null);
                }

                SqliteConnection.ClearAllPools();
                try { File.Delete(dbPath); } catch (IOException) { }
            }
        }
    }
}
