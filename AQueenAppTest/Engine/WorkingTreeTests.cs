using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#835: a directory reachable through many links is expanded once per walk, and a walk
    // over the entry limit reports failure instead of a truncated tree.
    [TestClass]
    public class WorkingTreeTests
    {
        private string _root;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "aqueen-tree-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            DirectoryLinks.DeleteLinksUnder(_root);
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        [Timeout(5000)]
        public void TryEnumerate_TwoLinksPerLevel_IsNotExponential()
        {
            // Arrange: security-critic probe, d0..d17 each hold two links to the next level (2^18 paths).
            const int depth = 18;
            for (var i = 0; i <= depth; i++)
            {
                Directory.CreateDirectory(Path.Combine(_root, "d" + i));
            }
            File.WriteAllText(Path.Combine(_root, "d" + depth, "leaf.txt"), "x");
            for (var i = 0; i < depth; i++)
            {
                DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "d" + i, "a"), Path.Combine(_root, "d" + (i + 1)));
                DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "d" + i, "b"), Path.Combine(_root, "d" + (i + 1)));
            }

            // Act
            var listed = WorkingTree.TryEnumerate(_root, out var entries);

            // Assert
            Assert.IsTrue(listed);
            Assert.IsTrue(entries.Count < 1000, $"entries={entries.Count}");
        }

        [TestMethod]
        public void TryEnumerate_BuildArtifactDirsOverTheLimit_AreSkippedNotCounted()
        {
            // Arrange: build output alone exceeds the limit; callers drop these paths anyway.
            foreach (var dir in new[] { "bin", "obj", "node_modules", Path.Combine("tests", "obj") })
            {
                Directory.CreateDirectory(Path.Combine(_root, dir));
                for (var i = 0; i < 10; i++)
                {
                    File.WriteAllText(Path.Combine(_root, dir, $"a{i}.dll"), "x");
                }
            }
            Directory.CreateDirectory(Path.Combine(_root, "tests"));
            File.WriteAllText(Path.Combine(_root, "tests", "ATests.cs"), "x");
            File.WriteAllText(Path.Combine(_root, "Program.cs"), "x");

            // Act
            var listed = WorkingTree.TryEnumerate(_root, out var entries, maxEntries: 10);

            // Assert
            Assert.IsTrue(listed, "build output must not count toward the limit");
            CollectionAssert.AreEquivalent(
                new[] { "Program.cs", "tests/ATests.cs" },
                entries.Select(e => e.RelativePath).ToArray());
        }

        [TestMethod]
        public void TryEnumerate_LinkNamedLikeABuildArtifactDir_IsSkippedAsTheCallersFilterDid()
        {
            // Arrange: FileBaseline and RubricEvidence already dropped any path with a bin/obj segment.
            var outside = _root + "-outside";
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "Injected.cs"), "x");
            Directory.CreateDirectory(Path.Combine(_root, "tests"));
            File.WriteAllText(Path.Combine(_root, "tests", "ATests.cs"), "x");
            try
            {
                DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "tests", "bin"), outside);

                // Act
                WorkingTree.TryEnumerate(_root, out var entries);

                // Assert
                CollectionAssert.AreEquivalent(new[] { "tests/ATests.cs" }, entries.Select(e => e.RelativePath).ToArray());
            }
            finally
            {
                DirectoryLinks.DeleteLinksUnder(_root);
                Directory.Delete(outside, recursive: true);
            }
        }

        [TestMethod]
        public void TryEnumerate_OverTheEntryLimit_ReturnsFalseWithNoEntries()
        {
            // Arrange
            for (var i = 0; i < 5; i++)
            {
                File.WriteAllText(Path.Combine(_root, $"f{i}.txt"), "x");
            }

            // Act
            var listed = WorkingTree.TryEnumerate(_root, out var entries, maxEntries: 4);

            // Assert
            Assert.IsFalse(listed, "a truncated walk must not read as a complete one");
            Assert.AreEqual(0, entries.Count);
        }
    }
}
