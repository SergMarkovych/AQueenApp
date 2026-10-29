using AQueen.App.BackgroundTasks;
using AQueen.Tests.Engine;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#879: whether a link stays inside the walked tree is decided on the resolved target
    // alone, so every case runs without link privileges. A file symlink needs Developer
    // Mode on Windows, which left the real-link test Inconclusive in CI; it stays as a
    // second layer. A directory junction needs no privilege, so the wiring test uses one.
    [TestClass]
    public class WorkingTreeFingerprintLinkSeamTests
    {
        private static readonly string FakeRoot = Path.Combine(Path.GetTempPath(), "aqueen-fake-root");

        private string _root;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-fp-seam-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_root, "src"));
            File.WriteAllText(Path.Combine(_root, "src", "a.cs"), "class A {}");
            Directory.CreateDirectory(Path.Combine(_root, "target"));
        }

        [TestCleanup]
        public void Cleanup()
        {
            DirectoryLinks.DeleteLinksUnder(_root);
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }

        [TestMethod]
        [DataRow("src/Foo.cs", false, true)]
        [DataRow("src", true, true)]
        [DataRow(".", true, true)]
        [DataRow("build", false, true)]
        [DataRow("build", true, false)]
        [DataRow("bin/Foo.cs", false, false)]
        [DataRow("src/obj", true, false)]
        [DataRow("src/obj/A.csproj.nuget.g.targets", false, false)]
        [DataRow("node_modules/pkg/index.js", false, false)]
        [DataRow(".git/hooks/pre-commit", false, false)]
        [DataRow(".git", true, false)]
        [DataRow("../outside/Foo.cs", false, false)]
        [DataRow("../aqueen-fake-root-evil/Foo.cs", false, false)]
        public void StaysInWalkedTree_DecidesOnTheResolvedTarget(string relativeTarget, bool isDirectory, bool expected)
        {
            // Arrange
            var target = new ResolvedLink(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(FakeRoot, relativeTarget))), isDirectory);

            // Act
            var stays = LinkTargets.StaysInWalkedTree(FakeRoot, target);

            // Assert
            Assert.AreEqual(expected, stays);
        }

        [TestMethod]
        public void StaysInWalkedTree_DanglingLink_DoesNotStay()
        {
            // Arrange
            ResolvedLink? dangling = null;

            // Act
            var stays = LinkTargets.StaysInWalkedTree(FakeRoot, dangling);

            // Assert
            Assert.IsFalse(stays);
        }

        // The fingerprint asks the injected resolver about each link it walks.
        [TestMethod]
        [DataRow("bin/Foo.cs", false)]
        [DataRow("obj/A.csproj.nuget.g.targets", false)]
        [DataRow("node_modules", true)]
        [DataRow(".git/hooks", true)]
        [DataRow("../elsewhere", true)]
        [DataRow(null, false)]
        public async Task LinkResolvedOutsideTheWalkedTree_RefusesTheResume(string relativeTarget, bool isDirectory)
        {
            // Arrange
            var resolver = new FakeResolver(relativeTarget is null ? null : new ResolvedLink(InRoot(relativeTarget), isDirectory));
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "src", "Lib"), Path.Combine(_root, "target"));
            var fingerprint = new WorkingTreeFingerprint(NullLogger<WorkingTreeFingerprint>.Instance) { LinkResolver = resolver };

            // Act
            var result = await fingerprint.ComputeWithReasonAsync(_root, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsNull(result.Value);
            Assert.AreEqual("a link in the tree leads outside it (src/Lib)", result.Refusal);
            Assert.AreEqual(Path.GetFullPath(Path.Combine(_root, "src", "Lib")), Path.GetFullPath(resolver.Asked.Single()));
        }

        [TestMethod]
        public async Task LinkResolvedInsideTheWalkedTree_IsFingerprinted()
        {
            // Arrange
            var resolver = new FakeResolver(new ResolvedLink(InRoot("target"), IsDirectory: true));
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "src", "Lib"), Path.Combine(_root, "target"));
            var fingerprint = new WorkingTreeFingerprint(NullLogger<WorkingTreeFingerprint>.Instance) { LinkResolver = resolver };

            // Act
            var result = await fingerprint.ComputeAsync(_root, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(result);
            Assert.HasCount(1, resolver.Asked);
        }

        private string InRoot(string relative) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(_root, relative)));

        private sealed class FakeResolver(ResolvedLink? target) : ILinkTargetResolver
        {
            public List<string> Asked { get; } = [];

            public ResolvedLink? Resolve(string linkPath)
            {
                Asked.Add(linkPath);
                return target;
            }
        }
    }
}
