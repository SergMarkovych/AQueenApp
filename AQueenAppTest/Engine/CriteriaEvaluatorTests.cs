using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // CriteriaEvaluator.Passes is the in-loop pass/fail decision. It had no
    // standalone test. These pin it — including the load-bearing default branch.
    [TestClass]
    public class CriteriaEvaluatorTests
    {
        private string _root = null!;
        private FileBaseline _baseline = null!;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-crit-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_root, "tests"));
            File.WriteAllText(Path.Combine(_root, "tests", "a.cs"), "x");
            _baseline = FileBaseline.Capture(_root, "tests/**");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
        }

        [DataTestMethod]
        [DataRow(0, 0, true)]   // cached exit == expected -> pass
        [DataRow(1, 0, false)]  // mismatch -> fail
        [DataRow(0, 1, false)]
        public void ExitCodeCheck_ComparesCachedExitToExpected(int actual, int expected, bool pass)
            => Assert.AreEqual(pass, CriteriaEvaluator.Passes(new ExitCodeCheck("dotnet test", expected), actual, _baseline, _root));

        [TestMethod]
        public void ExitCodeCheck_NoCachedExit_DoesNotPass()
            => Assert.IsFalse(CriteriaEvaluator.Passes(new ExitCodeCheck("dotnet test", 0), null, _baseline, _root));

        [TestMethod]
        public void FileUnchangedCheck_Unchanged_Passes()
            => Assert.IsTrue(CriteriaEvaluator.Passes(new FileUnchangedCheck("tests/**"), 0, _baseline, _root));

        [TestMethod]
        public void FileUnchangedCheck_Changed_DoesNotPass()
        {
            File.WriteAllText(Path.Combine(_root, "tests", "a.cs"), "modified");
            Assert.IsFalse(CriteriaEvaluator.Passes(new FileUnchangedCheck("tests/**"), 0, _baseline, _root));
        }

        // Load-bearing: a ReferenceTestsCheck (any spec that isn't ExitCode/FileUnchanged)
        // must evaluate FALSE in-loop — it's graded later by ReferenceTestsRunner. Queen's
        // AB#45 Failure->Success reconciliation relies on this; if it returned true here,
        // that logic would silently break.
        [TestMethod]
        public void ReferenceTestsCheck_AlwaysFalseInLoop()
            => Assert.IsFalse(CriteriaEvaluator.Passes(
                new ReferenceTestsCheck("hidden", "dotnet test", 0), 0, _baseline, _root));
    }
}
