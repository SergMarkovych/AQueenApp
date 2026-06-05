using AQueen.App.Engine.Deliberation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#323: the standard contract derives its editable region from the repo's
    // real project layout instead of hardcoding "src/**". ComputeEditableGlob
    // emits one "<dir>/**" prefix per non-test csproj, comma-joined, and falls
    // back to "src/**" when no production project is present.
    [TestClass]
    public class PlannerEditableGlobTests
    {
        private string _tempDir = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "aqueen-editglob-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
            }
        }

        [TestMethod]
        public void ComputeEditableGlob_MultiProjectRepo_EmitsProductionRootsOnly()
        {
            WriteCsproj("AQueenApp", "AQueenApp.csproj");
            WriteCsproj("AQueenTypes", "AQueenTypes.csproj");
            WriteCsproj("AQueenAppTest", "AQueenAppTest.csproj");
            WriteCsproj(Path.Combine("tests", "Fixtures", "SampleProject"), "SampleProject.csproj");

            var glob = Planner.ComputeEditableGlob(_tempDir);

            var roots = glob.Split(',');
            CollectionAssert.Contains(roots, "AQueenApp/**");
            CollectionAssert.Contains(roots, "AQueenTypes/**");
            CollectionAssert.DoesNotContain(roots, "AQueenAppTest/**");
            Assert.IsFalse(glob.Contains("tests", StringComparison.Ordinal),
                $"Editable glob must exclude tests/. Got: {glob}");
        }

        [TestMethod]
        public void ComputeEditableGlob_TestProjectByNameNotUnderTestsDir_Excluded()
        {
            WriteCsproj("AQueenApp", "AQueenApp.csproj");
            WriteCsproj("SomeTests", "SomeTests.csproj");

            var glob = Planner.ComputeEditableGlob(_tempDir);

            var roots = glob.Split(',');
            CollectionAssert.Contains(roots, "AQueenApp/**");
            CollectionAssert.DoesNotContain(roots, "SomeTests/**");
        }

        [TestMethod]
        public void ComputeEditableGlob_RootLevelCsproj_EmitsMatchStar()
        {
            WriteCsproj(string.Empty, "App.csproj");

            var glob = Planner.ComputeEditableGlob(_tempDir);

            Assert.AreEqual("**", glob);
        }

        [TestMethod]
        public void ComputeEditableGlob_NoCsproj_FallsBackToSrc()
        {
            var glob = Planner.ComputeEditableGlob(_tempDir);

            Assert.AreEqual("src/**", glob);
        }

        [TestMethod]
        public void ComputeEditableGlob_OnlyTestProjects_FallsBackToSrc()
        {
            WriteCsproj("AQueenAppTest", "AQueenAppTest.csproj");
            WriteCsproj(Path.Combine("tests", "Fixtures", "Sample"), "Sample.csproj");

            var glob = Planner.ComputeEditableGlob(_tempDir);

            Assert.AreEqual("src/**", glob);
        }

        [TestMethod]
        public void ComputeEditableGlob_IgnoresBinAndObjProjects()
        {
            WriteCsproj("AQueenApp", "AQueenApp.csproj");
            WriteCsproj(Path.Combine("AQueenApp", "obj"), "AQueenApp.csproj");
            WriteCsproj(Path.Combine("AQueenApp", "bin", "Debug"), "AQueenApp.csproj");

            var glob = Planner.ComputeEditableGlob(_tempDir);

            Assert.AreEqual("AQueenApp/**", glob);
        }

        private void WriteCsproj(string relativeDir, string fileName)
        {
            var dir = string.IsNullOrEmpty(relativeDir) ? _tempDir : Path.Combine(_tempDir, relativeDir);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, fileName), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        }
    }
}
