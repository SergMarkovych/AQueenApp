using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.Tests.Engine;
using AQueen.Tests.TestBase;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#879: a resume the fingerprint refuses for a git config pointer or a link tells the
    // owner which one, not "too large or unreadable", so the owner knows what to fix.
    [TestClass]
    public class ResumeRefusalReasonTests
    {
        private InMemoryRunIndex _index;
        private RunPauseService _pauses;
        private string _repo;

        [TestInitialize]
        public void Setup()
        {
            _repo = Path.Combine(Path.GetTempPath(), $"aqueen-refusal-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_repo, "src"));
            File.WriteAllText(Path.Combine(_repo, "src", "a.cs"), "class A {}");
            Directory.CreateDirectory(Path.Combine(_repo, ".git"));
            File.WriteAllText(Path.Combine(_repo, ".git", "HEAD"), "ref: refs/heads/main\n");
            File.WriteAllText(Path.Combine(_repo, ".git", "config"), "[core]\n\tbare = false\n");
            _index = new InMemoryRunIndex(TimeProvider.System);
            _pauses = PauseServices.For(_index, fingerprint: new WorkingTreeFingerprint(NullLogger<WorkingTreeFingerprint>.Instance));
        }

        [TestCleanup]
        public void Cleanup()
        {
            _pauses.Dispose();
            DirectoryLinks.DeleteLinksUnder(_repo);
            try
            {
                Directory.Delete(_repo, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }

        [TestMethod]
        public async Task HooksPathIntoObjSetWhilePaused_TheRefusalNamesIt()
        {
            // Arrange
            var runId = await PausedRunAsync().ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_repo, ".git", "config"), "[core]\n\thooksPath = obj/hooks\n").ConfigureAwait(false);

            // Act
            var result = await _pauses.ResumeAsync(runId, "go", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.WorkingTreeChanged, result.Status);
            StringAssert.Contains(result.Message, "git config points git outside the checked files (core.hooksPath -> obj/hooks)");
            Assert.IsFalse(result.Message.Contains("too large", StringComparison.Ordinal), result.Message);
        }

        [TestMethod]
        public async Task LinkOutOfTheTreeAddedWhilePaused_TheRefusalNamesIt()
        {
            // Arrange
            var runId = await PausedRunAsync().ConfigureAwait(false);
            var outside = Path.Combine(Path.GetTempPath(), $"aqueen-refusal-out-{Guid.NewGuid():N}");
            Directory.CreateDirectory(outside);
            try
            {
                DirectoryLinks.CreateOrInconclusive(Path.Combine(_repo, "src", "Lib"), outside);

                // Act
                var result = await _pauses.ResumeAsync(runId, "go", CancellationToken.None).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(RunResumeStatus.WorkingTreeChanged, result.Status);
                StringAssert.Contains(result.Message, "a link in the tree leads outside it (src/Lib)");
                Assert.IsFalse(result.Message.Contains("too large", StringComparison.Ordinal), result.Message);
            }
            finally
            {
                DirectoryLinks.DeleteLinksUnder(_repo);
                Directory.Delete(outside, recursive: true);
            }
        }

        private async Task<string> PausedRunAsync()
        {
            var runId = _index.Register("goal", _repo).RunId;
            _index.MarkRunning(runId);
            Assert.IsTrue(await _pauses.PauseAsync(runId, 1, "which db?", CancellationToken.None).ConfigureAwait(false));
            Assert.IsNotNull(_index.Get(runId).Pause.Fingerprint, "control: the clean tree must fingerprint at the pause");
            return runId;
        }
    }
}
