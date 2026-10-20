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
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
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
        public void Capture_DirLinkedOutsideTheRoot_IsNotFollowed()
        {
            // AB#804 N4: a junction under tests/ must not pull outside files into the baseline.
            var outside = _root + "-outside";
            Directory.CreateDirectory(outside);
            try
            {
                File.WriteAllText(Path.Combine(outside, "Outside.cs"), "// outside");
                var link = Path.Combine(_root, "tests", "linked");
                DirectoryLinks.CreateOrInconclusive(link, outside);

                FileBaseline baseline;
                try
                {
                    baseline = FileBaseline.Capture(_root, "tests/**");
                }
                finally
                {
                    Directory.Delete(link);
                }

                CollectionAssert.AreEqual(new[] { "tests/CalculatorTests.cs" }, baseline.Hashes.Keys.ToArray());
            }
            finally
            {
                try { Directory.Delete(outside, recursive: true); } catch (IOException) { }
            }
        }
    }
}
