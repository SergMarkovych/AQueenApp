using AQueen.App.BackgroundTasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#887: what a resumed build reads must be in the fingerprint. MSBuild, NuGet and the
    // SDK resolver read Directory.Build.*, Directory.Packages.props, NuGet.config and
    // global.json from every folder above the working dir, so those files are hashed at each
    // ancestor level; and build/ and dist/ may hold a project (the NUKE build/_build layout),
    // so they are walked like source. bin/, obj/, node_modules/, .git and the IDE and tool
    // caches (.vs is rewritten and locked while a solution is open) stay out of the walk.
    [TestClass]
    public class WorkingTreeFingerprintScopeTests
    {
        private readonly WorkingTreeFingerprint _fingerprint = new(NullLogger<WorkingTreeFingerprint>.Instance);
        private string _root;
        private string _repo;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-fp-scope-{Guid.NewGuid():N}");
            _repo = Path.Combine(_root, "outer", "repo");
            Write(InRepo("src/A/A.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }

        // relativeUp is from the working dir; existedBefore false is a file created while paused.
        [TestMethod]
        [DataRow("../Directory.Build.props", true)]
        [DataRow("../../Directory.Build.props", true)]
        [DataRow("../Directory.Build.targets", true)]
        [DataRow("../../Directory.Packages.props", true)]
        [DataRow("../global.json", true)]
        [DataRow("../NuGet.config", false)]
        [DataRow("../../Directory.Build.rsp", false)]
        [DataRow("../.globalconfig", false)]
        [DataRow("../../.globalconfig", true)]
        [DataRow("../.editorconfig", true)]
        [DataRow("../../.editorconfig", false)]
        public async Task AncestorBuildFileChangedWhilePaused_ChangesTheFingerprint(string relativeUp, bool existedBefore)
        {
            // Arrange
            var path = InRepo(relativeUp);
            if (existedBefore)
            {
                Write(path, "<Project />");
            }

            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Write(path, "<Project><Import Project=\"planted.targets\" /></Project>");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task AncestorBuildFileRemovedWhilePaused_ChangesTheFingerprint()
        {
            // Arrange
            var path = InRepo("../Directory.Build.props");
            Write(path, "<Project />");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            File.Delete(path);

            // Assert
            Assert.IsNotNull(before);
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // Only those exact names, directly in each ancestor: anything else up there is not read.
        [TestMethod]
        [DataRow("../notes.txt")]
        [DataRow("../sibling/Directory.Build.props")]
        public async Task OtherFileAboveTheWorkingDirEdited_DoesNotChangeTheFingerprint(string relativeUp)
        {
            // Arrange
            var path = InRepo(relativeUp);
            Write(path, "one");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Write(path, "two");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task UnreadableAncestorNuGetConfig_RefusesTheResume_AndNamesIt()
        {
            // Arrange
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("only Windows keeps an exclusively opened file from being read.");
            }

            var config = InRepo("../NuGet.config");
            Write(config, "<configuration />");
            WorkingTreeFingerprintResult result;
            using (new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                // Act
                result = await _fingerprint.ComputeWithReasonAsync(_repo, CancellationToken.None).ConfigureAwait(false);
            }

            // Assert
            Assert.IsNull(result.Value);
            StringAssert.Contains(result.Refusal, config);
        }

        [TestMethod]
        [DataRow("build/_build/Build.cs")]
        [DataRow("build/_build/_build.csproj")]
        [DataRow("build/Directory.Build.props")]
        [DataRow("dist/app/Program.cs")]
        public async Task EditInsideBuildOrDist_ChangesTheFingerprint(string relative)
        {
            // Arrange
            var path = InRepo(relative);
            Write(path, "class Build { }");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Write(path, "class Build { static void Planted() { } }");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // The resume purge deletes bin/ and obj/ wherever they are, build/_build included.
        [TestMethod]
        [DataRow("build/_build/obj/_build.csproj.nuget.g.targets")]
        [DataRow("build/_build/bin/Debug/_build.dll")]
        [DataRow("node_modules/pkg/index.js")]
        [DataRow(".vs/AQueen/v17/.suo")]
        [DataRow(".vscode/settings.json")]
        [DataRow(".idea/workspace.xml")]
        [DataRow(".venv/Lib/site-packages/pkg/mod.py")]
        [DataRow(".cache/tool/state.json")]
        [DataRow(".next/cache/x.json")]
        [DataRow("src/__pycache__/mod.cpython-312.pyc")]
        [DataRow(".pytest_cache/v/cache/lastfailed")]
        public async Task EditInsideASkippedDir_DoesNotChangeTheFingerprint(string relative)
        {
            // Arrange
            Write(InRepo("build/_build/Build.cs"), "class Build { }");
            var path = InRepo(relative);
            Write(path, "one");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Write(path, "two");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task UnchangedTree_WithAncestorBuildFilesAndABuildProject_StillMatches()
        {
            // Arrange
            Write(InRepo("../Directory.Build.props"), "<Project />");
            Write(InRepo("../../NuGet.config"), "<configuration />");
            Write(InRepo("build/_build/Build.cs"), "class Build { }");
            Write(InRepo("dist/app/Program.cs"), "class Program { }");

            // Act
            var first = await FingerprintAsync().ConfigureAwait(false);
            var second = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(first);
            Assert.AreEqual(first, second);
        }

        private Task<string> FingerprintAsync() => _fingerprint.ComputeAsync(_repo, CancellationToken.None);

        private string InRepo(string relative) => Path.GetFullPath(Path.Combine(_repo, relative.Replace('/', Path.DirectorySeparatorChar)));

        private static void Write(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
        }
    }
}
