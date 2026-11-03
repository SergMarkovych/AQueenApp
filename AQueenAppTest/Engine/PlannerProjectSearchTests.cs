using AQueen.App.Engine.Deliberation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#829: the project-file search (run-start refusal, test roots, editable glob) does not walk
    // tool, cache or build-output folders, but does walk build/, where a .NET repo may keep a project.
    [TestClass]
    public class PlannerProjectSearchTests
    {
        private string _dir;

        [TestInitialize]
        public void Setup() => _dir = Directory.CreateTempSubdirectory("aqueen-projsearch-").FullName;

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        [DataRow("node_modules/pkg/tests/Pkg.Tests/Pkg.Tests.csproj")]
        [DataRow(".git/modules/sub/tests/Sub.Tests/Sub.Tests.csproj")]
        [DataRow("bin/Debug/tests/App.Tests/App.Tests.csproj")]
        [DataRow(".vs/tests/App.Tests/App.Tests.csproj")]
        public void ATestProjectOnlyUnderASkippedFolder_IsNotCounted(string relativePath)
        {
            // Arrange
            Write(relativePath);

            // Act
            var count = Planner.CountTestProjects(_dir);
            var roots = Planner.TestRootsGlob(_dir);
            var hasProject = Planner.HasDotNetProject(_dir);

            // Assert
            Assert.AreEqual(0, count);
            Assert.AreEqual(string.Empty, roots);
            Assert.IsFalse(hasProject);
        }

        [TestMethod]
        public void AProjectUnderBuild_IsTheFoldersOwn()
        {
            // Arrange
            Write("build/_build.csproj");

            // Act
            var hasProject = Planner.HasDotNetProject(_dir);
            var editable = Planner.ComputeEditableGlob(_dir);

            // Assert
            Assert.IsTrue(hasProject);
            Assert.AreEqual("build/**", editable);
        }

        private void Write(string relativePath)
        {
            var path = Path.Combine(_dir, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        }
    }
}
