using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#825: the host's configuration treats appsettings.json as optional, so a host whose
    // content root has none (a launch from the wrong directory) must fail at startup rather
    // than boot with no AllowedHosts and a fresh aqueen.db in that directory.
    [TestClass]
    public class StartupContentRootTests
    {
        private string _contentRoot;

        [TestInitialize]
        public void Setup()
        {
            _contentRoot = Directory.CreateTempSubdirectory("aqueen-no-appsettings-").FullName;
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_contentRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup; a leaked empty temp folder is harmless.
            }
        }

        [TestMethod]
        public void Build_ContentRootWithoutAppSettings_FailsNamingThePath()
        {
            // Retrieve
            var builder = AQueenApp.Program.CreateHostBuilder(["--contentRoot", _contentRoot]);

            // Capture
            var thrown = Assert.ThrowsExactly<FileNotFoundException>(() => builder.Build().Dispose());

            // Assert
            Assert.AreEqual(Path.Combine(_contentRoot, "appsettings.json"), thrown.FileName);
            StringAssert.Contains(thrown.Message, Path.Combine(_contentRoot, "appsettings.json"));
            StringAssert.Contains(thrown.Message, "--contentRoot");
        }
    }
}
