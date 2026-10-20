using AQueen.App.Business.Run;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    [TestClass]
    public class RunArtifactReaderTests
    {
        private string _dir;
        private string _path;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"aqueen-reader-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            _path = Path.Combine(_dir, "diff.json");
            File.WriteAllText(_path, "{}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task OpenSharedAsync_SharingViolationShorterThanTheBudget_OpensOnceReleased()
        {
            // Arrange
            var holder = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var open = RunArtifactReader.OpenSharedAsync(_path, CancellationToken.None);
            await Task.Delay(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
            await holder.DisposeAsync().ConfigureAwait(false);

            // Act
            await using var stream = await open.ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(stream);
        }

        [TestMethod]
        public async Task OpenSharedAsync_SharingViolationOutlastingTheBudget_Throws()
        {
            // Arrange
            await using var holder = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            // Act
            var thrown = await Assert.ThrowsExactlyAsync<IOException>(
                () => RunArtifactReader.OpenSharedAsync(_path, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(unchecked((int)0x80070020), thrown.HResult);
        }

        [TestMethod]
        public async Task OpenSharedAsync_FileMissingShorterThanTheBudget_OpensOnceRecreated()
        {
            // Arrange
            File.Delete(_path);
            var open = RunArtifactReader.OpenSharedAsync(_path, CancellationToken.None);
            await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            await File.WriteAllTextAsync(_path, "{}").ConfigureAwait(false);

            // Act
            await using var stream = await open.ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(stream);
        }

        [TestMethod]
        public async Task OpenSharedAsync_FileGenuinelyAbsent_ReturnsNullWithinTheBudget()
        {
            // Arrange
            File.Delete(_path);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();

            // Act
            var stream = await RunArtifactReader.OpenSharedAsync(_path, CancellationToken.None).ConfigureAwait(false);
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);

            // Assert
            Assert.IsNull(stream);
            Assert.IsTrue(elapsed < TimeSpan.FromSeconds(1), $"Absent file took {elapsed} to report not-written-yet.");
        }
    }
}
