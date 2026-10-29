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

namespace AQueen.Tests.Engine
{
    // AB#862: no test can reach the owner's real %LOCALAPPDATA%\AQueen. The test assembly's
    // module initializer points both store defaults at a per-process temp root and makes a
    // store aimed at the real root throw.
    [TestClass]
    public class TestSecretRootGuardTests
    {
        private static readonly string RealRoot =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AQueen");

        [TestMethod]
        public void HostStoreDefaultDirectory_InTheTestProcess_IsNotTheRealStore()
        {
            // Assert
            Assert.IsFalse(IsUnderRealRoot(DpapiHostSecretStore.DefaultDirectory), DpapiHostSecretStore.DefaultDirectory);
        }

        [TestMethod]
        public void HelperDefaultDirectory_InTheTestProcess_IsNotTheRealStore()
        {
            // Assert
            Assert.IsFalse(IsUnderRealRoot(HostSecretStoreApiTokenSource.DefaultDirectory), HostSecretStoreApiTokenSource.DefaultDirectory);
        }

        [TestMethod]
        [DataRow("secrets")]
        [DataRow("")]
        public void HostStore_AimedAtTheRealRoot_Throws(string child)
        {
            // Act
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => new DpapiHostSecretStore(Path.Combine(RealRoot, child)));

            // Assert
            StringAssert.Contains(thrown.Message, "test");
        }

        [TestMethod]
        public void HelperSource_AimedAtTheRealRoot_Throws()
        {
            // Act
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => new HostSecretStoreApiTokenSource(Path.Combine(RealRoot, "secrets")));

            // Assert
            StringAssert.Contains(thrown.Message, "test");
        }

        // A host built WITHOUT UseTestApiToken() runs the production store registration; its
        // token must land in the test root.
        [TestMethod]
        public void HostWithoutTestToken_WritesItsTokenToTheTestRoot()
        {
            // Arrange
            var dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-secret-root-{Guid.NewGuid():N}.db");
            try
            {
                using var factory = new WebApplicationFactory<AQueenApp.Program>()
                    .WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Default", $"Data Source={dbPath}"));

                // Act — resolving services starts the host, which creates the token.
                var store = factory.Services.GetRequiredService<IHostSecretStore>();
                using (var context = factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>().CreateDbContext())
                {
                    context.Database.Migrate();
                }

                // Assert
                Assert.AreEqual(TestSecretRoot.Directory, store.Location);
                Assert.IsFalse(IsUnderRealRoot(store.Location), store.Location);
                if (OperatingSystem.IsWindows())
                {
                    Assert.IsTrue(File.Exists(Path.Combine(TestSecretRoot.Directory, ApiTokenContract.SecretName + ".dpapi")), "the token file must be in the test root");
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { File.Delete(dbPath); } catch (IOException) { }
            }
        }

        private static bool IsUnderRealRoot(string directory)
            => Path.GetFullPath(directory).StartsWith(RealRoot, StringComparison.OrdinalIgnoreCase);
    }
}
