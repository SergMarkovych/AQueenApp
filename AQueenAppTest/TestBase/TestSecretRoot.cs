using System.Runtime.CompilerServices;
using AQueen.App.Engine.ModelGateway;
using AQueen.Helper;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.TestBase
{
    // AB#862: before any test code runs, the host-only secret store and the Helper's reader
    // default to a per-process temp root, and a store aimed at the real %LOCALAPPDATA%\AQueen
    // throws. A WebApplicationFactory host built without UseTestApiToken() therefore writes
    // its API token here, never into the owner's store.
    internal static class TestSecretRoot
    {
        public static string Directory { get; private set; }

        [ModuleInitializer]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
            Justification = "The test assembly must redirect the secret store before any host is built, including hosts built during test discovery.")]
        internal static void Redirect()
        {
            Directory = Path.Combine(Path.GetTempPath(), $"aqueen-test-secrets-{Environment.ProcessId}-{Guid.NewGuid():N}", "secrets");
            DpapiHostSecretStore.UseTestRoot(Directory);
            HostSecretStoreApiTokenSource.UseTestRoot(Directory);
        }
    }

    [TestClass]
    public static class TestSecretRootCleanup
    {
        [AssemblyCleanup]
        public static void DeleteTestSecretRoot()
        {
            try { System.IO.Directory.Delete(Path.GetDirectoryName(TestSecretRoot.Directory), recursive: true); } catch (IOException) { }
        }
    }
}
