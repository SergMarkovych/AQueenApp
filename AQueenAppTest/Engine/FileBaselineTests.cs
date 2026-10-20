using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#313: FileBaseline.Capture must ignore build/cache output (bin, obj, ...)
    // regardless of the glob. The default contract's FileUnchangedCheck glob is
    // "tests/**", which also matches tests/**/bin and tests/**/obj. A src-only
    // edit rebuilds and drops a fresh assembly into the test project's bin/, so
    // without the exclusion HasChanged returns true and the run is falsely
    // aborted as a tests-modified contract violation. Real test-SOURCE changes
    // under the glob must still be detected.
    [TestClass]
    public class FileBaselineTests
    {
        private string _root;
        private readonly List<string> _outside = [];

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-baseline-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_root, "tests"));
            File.WriteAllText(Path.Combine(_root, "tests", "CalculatorTests.cs"), "// original test source");
        }

        [TestCleanup]
        public void Cleanup()
        {
            DirectoryLinks.DeleteLinksUnder(_root);
            foreach (var dir in _outside.Append(_root))
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }

        [TestMethod]
        public void HasChanged_NewFileUnderBinAndObj_IsExcluded_ReturnsFalse()
        {
            // Baseline captured before any build output exists.
            var baseline = FileBaseline.Capture(_root, "tests/**");

            // Simulate a rebuild dropping fresh artifacts into tests/**/bin and
            // tests/**/obj — these match "tests/**" but are build output.
            var binDir = Path.Combine(_root, "tests", "bin", "Debug");
            var objDir = Path.Combine(_root, "tests", "obj", "Debug");
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(objDir);
            File.WriteAllText(Path.Combine(binDir, "Dependency.dll"), "fresh build artifact");
            File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}");

            Assert.IsFalse(baseline.HasChanged(_root, "tests/**"),
                "Build output under tests/**/bin and tests/**/obj must not change the baseline.");
        }

        [TestMethod]
        public void HasChanged_RealTestSourceEdited_IsDetected_ReturnsTrue()
        {
            var baseline = FileBaseline.Capture(_root, "tests/**");

            // A genuine edit to test SOURCE (not build output) must still trip.
            File.WriteAllText(Path.Combine(_root, "tests", "CalculatorTests.cs"), "// MODIFIED test source");

            Assert.IsTrue(baseline.HasChanged(_root, "tests/**"),
                "A real change to a test source file under the glob must be detected.");
        }

        [TestMethod]
        public void Capture_DirLinkUnderGlob_IsRecordedAsLinkNotFollowed()
        {
            // AB#804 N4: the link is a keyed entry; the outside tree is never read.
            var outside = NewOutsideDir("Outside.cs");
            var link = Path.Combine(_root, "tests", "linked");
            DirectoryLinks.CreateOrInconclusive(link, outside);

            var baseline = FileBaseline.Capture(_root, "tests/**");

            CollectionAssert.AreEquivalent(new[] { "tests/CalculatorTests.cs", "tests/linked" }, baseline.Hashes.Keys.ToArray());
            StringAssert.StartsWith(baseline.Hashes["tests/linked"], "link:");
        }

        [TestMethod]
        public void HasChanged_JunctionAddedUnderTests_IsDetected()
        {
            // AB#804 security-critic probe: run_tests code can `mklink /J tests\Extra <dir>`
            // holding an injected test; skipping the link must not hide it.
            var baseline = FileBaseline.Capture(_root, "tests/**");
            var outside = NewOutsideDir("Injected.cs");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "tests", "Extra"), outside);

            Assert.IsTrue(baseline.HasChanged(_root, "tests/**"), "an added link under the glob is a change");
        }

        [TestMethod]
        public void HasChanged_LinkRetargeted_IsDetected()
        {
            var link = Path.Combine(_root, "tests", "linked");
            DirectoryLinks.CreateOrInconclusive(link, NewOutsideDir("A.cs"));
            var baseline = FileBaseline.Capture(_root, "tests/**");

            Directory.Delete(link);
            DirectoryLinks.CreateOrInconclusive(link, NewOutsideDir("B.cs"));

            Assert.IsTrue(baseline.HasChanged(_root, "tests/**"), "a retargeted link is a change");
        }

        [TestMethod]
        public void HasChanged_UnchangedLink_IsNotAChange()
        {
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "tests", "linked"), NewOutsideDir("A.cs"));
            var baseline = FileBaseline.Capture(_root, "tests/**");

            Assert.IsFalse(baseline.HasChanged(_root, "tests/**"));
        }

        [TestMethod]
        public void HasChanged_PreexistingInRootLink_TargetEdited_IsDetected()
        {
            // AB#804 security-critic probe: tests/Shared -> shared/ ships in the repo, so an
            // edit through the real path weakens a protected test.
            var shared = Path.Combine(_root, "shared");
            Directory.CreateDirectory(shared);
            File.WriteAllText(Path.Combine(shared, "SharedTests.cs"), "Assert.AreEqual(3, Add(1, 2));");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "tests", "Shared"), shared);
            var baseline = FileBaseline.Capture(_root, "tests/**");

            File.WriteAllText(Path.Combine(shared, "SharedTests.cs"), "Assert.IsTrue(true);");

            Assert.IsTrue(baseline.HasChanged(_root, "tests/**"), "a protected test reached through an in-root link was weakened");
        }

        [TestMethod]
        public void Capture_InRootLinkCycle_Terminates()
        {
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "tests", "Loop"), Path.Combine(_root, "tests"));

            var baseline = FileBaseline.Capture(_root, "tests/**");

            CollectionAssert.AreEquivalent(new[] { "tests/CalculatorTests.cs", "tests/Loop" }, baseline.Hashes.Keys.ToArray());
        }

        [TestMethod]
        public void Capture_GlobRootIsALink_IsRecorded()
        {
            // A link at the glob's own root hides everything the glob protects.
            var outside = NewOutsideDir("Injected.cs");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "spec"), outside);

            var baseline = FileBaseline.Capture(_root, "spec/**");

            CollectionAssert.AreEqual(new[] { "spec" }, baseline.Hashes.Keys.ToArray());
        }

        [TestMethod]
        public void HasChanged_TwoLinksToOneInRootTarget_TargetEdited_IsDetected()
        {
            // AB#835: the target is expanded once, under one of the links; the edit still shows.
            var shared = Path.Combine(_root, "shared");
            Directory.CreateDirectory(shared);
            File.WriteAllText(Path.Combine(shared, "SharedTests.cs"), "Assert.AreEqual(3, Add(1, 2));");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "tests", "A"), shared);
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "tests", "B"), shared);
            var baseline = FileBaseline.Capture(_root, "tests/**");

            File.WriteAllText(Path.Combine(shared, "SharedTests.cs"), "Assert.IsTrue(true);");

            Assert.IsTrue(baseline.HasChanged(_root, "tests/**"), "a protected test reached through two links was weakened");
        }

        [TestMethod]
        public void Capture_TwoLinksToOneInRootTarget_BothLinksRecorded()
        {
            var shared = Path.Combine(_root, "shared");
            Directory.CreateDirectory(shared);
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "tests", "A"), shared);
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "tests", "B"), shared);

            var baseline = FileBaseline.Capture(_root, "tests/**");

            StringAssert.StartsWith(baseline.Hashes["tests/A"], "link:");
            StringAssert.StartsWith(baseline.Hashes["tests/B"], "link:");
        }

        [TestMethod]
        public void HasChanged_TreeNowOverEntryLimit_IsAChange()
        {
            var baseline = FileBaseline.Capture(_root, "tests/**");

            Assert.IsTrue(baseline.HasChanged(_root, "tests/**", maxEntries: 1), "a tree that could not be walked was not compared");
        }

        [TestMethod]
        public void HasChanged_BaselineAndNowOverEntryLimit_IsAChange()
        {
            var baseline = FileBaseline.Capture(_root, "tests/**", maxEntries: 1);

            Assert.IsTrue(baseline.HasChanged(_root, "tests/**", maxEntries: 1), "two unwalked trees are not equal");
        }

        [TestMethod]
        public void HasChanged_JournaledBaselineOverEntryLimit_IsAChange()
        {
            // AB#528: the baseline is journaled as its hash set and restored on resume.
            var captured = FileBaseline.Capture(_root, "tests/**", maxEntries: 1);
            var json = System.Text.Json.JsonSerializer.Serialize(captured.Hashes, AQueen.Types.Serialization.AQueenJson.Options);
            var restored = FileBaseline.FromHashes(
                System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json, AQueen.Types.Serialization.AQueenJson.Options));

            Assert.IsTrue(restored.HasChanged(_root, "tests/**"), "the over-limit marker survives the journal");
        }

        private string NewOutsideDir(string fileName)
        {
            var dir = _root + "-outside-" + _outside.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, fileName), "class X {}");
            _outside.Add(dir);
            return dir;
        }
    }
}
