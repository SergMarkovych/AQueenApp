using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#887: the purge lists a directory, then descends into each subdirectory later, by
    // path. A directory (or one above it) swapped for a link in between would be followed
    // and every file under it deleted, outside the tree. Each directory is re-checked right
    // before it is entered; a link there refuses (a failure) rather than being followed.
    [TestClass]
    public class BuildOutputPurgeRaceTests
    {
        private string _root;
        private string _tree;
        private string _outside;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-purge-race-{Guid.NewGuid():N}");
            _tree = Path.Combine(_root, "tree");
            _outside = Path.Combine(_root, "outside");
            Write("src/A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("src/A/obj/Debug/net10.0/A.dll", "MZ");
            Write("src/A/obj/Debug/A.AssemblyInfo.cs", "// generated");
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

        // swapped: the directory moved out of the tree and replaced by a link to where it went;
        // entered: the directory the purge is about to enter when the swap happens.
        [TestMethod]
        [DataRow("src/A/obj/Debug", "src/A/obj/Debug")]
        [DataRow("src/A/obj", "src/A/obj/Debug")]
        [DataRow("src", "src")]
        public void DirSwappedForALinkBetweenListingAndDescent_IsNeverFollowed(string swapped, string entered)
        {
            // Arrange
            var swappedPath = InTree(swapped);
            var enteredPath = InTree(entered);
            var done = false;
            var moved = 0;
            void SwapOnce(string dir)
            {
                if (done || !string.Equals(Path.GetFullPath(dir), enteredPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                done = true;
                moved = Directory.EnumerateFiles(swappedPath, "*", SearchOption.AllDirectories).Count();
                Directory.Move(swappedPath, _outside);
                DirectoryLinks.CreateOrInconclusive(swappedPath, _outside);
            }

            // Act
            var failures = BuildOutputPurge.Purge(_tree, BuildOutputPurge.Everything, SwapOnce);

            // Assert
            Assert.IsTrue(done, "control: the swap happened");
            Assert.IsTrue(moved > 0, "control: the swapped directory held files");
            Assert.AreEqual(moved, Directory.EnumerateFiles(_outside, "*", SearchOption.AllDirectories).Count(), "nothing outside the tree was deleted");
            Assert.IsTrue(
                failures.Exists(f => string.Equals(f.RelativePath, entered, StringComparison.Ordinal) && f.Message.Contains("link", StringComparison.Ordinal)),
                "the purge refuses with a reason: " + string.Join("; ", failures.Select(f => $"{f.RelativePath}: {f.Message}")));
        }

        [TestMethod]
        public void UnswappedTree_IsClearedWithoutFailures()
        {
            // Arrange
            var entered = new List<string>();

            // Act
            var failures = BuildOutputPurge.Purge(_tree, BuildOutputPurge.Everything, entered.Add);

            // Assert
            Assert.AreEqual(0, failures.Count, string.Join("; ", failures.Select(f => $"{f.RelativePath}: {f.Message}")));
            Assert.IsFalse(Directory.Exists(InTree("src/A/obj")));
            Assert.IsTrue(File.Exists(InTree("src/A/A.csproj")));
            Assert.IsTrue(entered.Count > 0, "control: the seam saw each descent");
        }

        private string InTree(string relative) => Path.GetFullPath(Path.Combine(_tree, relative.Replace('/', Path.DirectorySeparatorChar)));

        private void Write(string relative, string content)
        {
            var path = InTree(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
        }
    }
}
