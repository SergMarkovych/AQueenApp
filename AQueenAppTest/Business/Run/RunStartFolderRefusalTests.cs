using AQueen.App.Business.Run;
using AQueen.Types.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // AB#829: the run-start folder refusal must not refuse any .NET folder the runtime already
    // works in: every bench fixture under tests/Fixtures starts a "Fix a bug" task as before.
    [TestClass]
    public class RunStartFolderRefusalTests
    {
        [TestMethod]
        public void EveryBenchFixture_StartsAFixBugTask()
        {
            // Arrange
            var fixtures = Directory.GetDirectories(Path.Combine(RepoRoot(), "tests", "Fixtures"));

            // Act
            var refused = fixtures
                .Select(dir => (Fixture: Path.GetFileName(dir), Refusal: RunFacade.StartFolderRefusal(dir, TaskKind.FixBug, RunMode.Governed)))
                .Where(r => r.Refusal is not null)
                .Select(r => $"{r.Fixture}: {r.Refusal.Value.Code} {r.Refusal.Value.Message}")
                .ToList();

            // Assert
            Assert.IsTrue(fixtures.Length > 0, "no fixtures found");
            Assert.AreEqual(0, refused.Count, string.Join(Environment.NewLine, refused));
        }

        private const string OldEmpty = "This folder is empty. AQueen works only on .NET projects for now: it needs a .sln, .slnx or .csproj file to build and test a change.";

        private const string NoProjectFile = "This folder has no .sln, .slnx or .csproj file. AQueen works only on .NET projects for now: it needs one to build and test a change.";

        private string _dir;

        [TestInitialize]
        public void Setup() => _dir = Directory.CreateTempSubdirectory("aqueen-ab913-folder-").FullName;

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // ADR-0025 D4 (AB#913): with feature tasks on, nothing but .git is an empty folder, and a new
        // app there is "not yet", whatever kind was asked for.
        [TestMethod]
        [DataRow("", TaskKind.FixBug, DisplayName = "empty, fix-bug")]
        [DataRow("", TaskKind.AddFeature, DisplayName = "empty, add-feature")]
        [DataRow(".git/", TaskKind.Refactor, DisplayName = ".git folder, clean-up-code")]
        [DataRow(".git", TaskKind.FixBug, DisplayName = ".git file (a worktree)")]
        public void FlagOn_AFolderWithNothingButGit_IsEmpty_NotYet(string entry, TaskKind kind)
        {
            // Arrange
            Add(entry);

            // Act
            var refusal = RunFacade.StartFolderRefusal(_dir, kind, RunMode.Governed, featureTasksEnabled: true);

            // Assert
            Assert.AreEqual((RunErrorCodes.NotDotNetProject, RunFacade.EmptyFolderNotYet), refusal);
            Assert.AreEqual("This folder is empty. Starting a new app here isn't available yet; open a folder that already has a .NET project.", RunFacade.EmptyFolderNotYet);
        }

        // With the flag off the wording is exactly as before: .git alone is "no project file".
        [TestMethod]
        [DataRow("", OldEmpty, DisplayName = "empty")]
        [DataRow(".git/", NoProjectFile, DisplayName = ".git folder")]
        [DataRow("README.md", NoProjectFile, DisplayName = "a file")]
        public void FlagOff_TheWordingIsUnchanged(string entry, string message)
        {
            // Arrange
            Add(entry);

            // Act
            var refusal = RunFacade.StartFolderRefusal(_dir, TaskKind.FixBug, RunMode.Governed);

            // Assert
            Assert.AreEqual((RunErrorCodes.NotDotNetProject, message), refusal);
        }

        [TestMethod]
        public void FlagOn_AFolderWithAFileBesideGit_IsNotEmpty()
        {
            // Arrange
            Add(".git/");
            Add("README.md");

            // Act
            var refusal = RunFacade.StartFolderRefusal(_dir, TaskKind.AddFeature, RunMode.Governed, featureTasksEnabled: true);

            // Assert
            Assert.AreEqual((RunErrorCodes.NotDotNetProject, NoProjectFile), refusal);
        }

        [TestMethod]
        [DataRow("", true)]
        [DataRow(".git/", true)]
        [DataRow(".GIT", true)]
        [DataRow("README.md", false)]
        [DataRow(".gitignore", false)]
        public void IsEmptyFolder_NothingButGit(string entry, bool empty)
        {
            // Arrange
            Add(entry);

            // Act
            var isEmpty = AQueen.App.Engine.Deliberation.Planner.IsEmptyFolder(_dir);

            // Assert
            Assert.AreEqual(empty, isEmpty);
        }

        // AB#913: a clean-up is checked by the folder's tests and freezes their roots.
        [TestMethod]
        public void CleanUp_WithoutATestProject_IsRefusedInItsOwnWords()
        {
            // Arrange
            Add("src/App/");
            File.WriteAllText(Path.Combine(_dir, "src", "App", "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");

            // Act
            var refusal = RunFacade.StartFolderRefusal(_dir, TaskKind.Refactor, RunMode.Governed, featureTasksEnabled: true);

            // Assert
            Assert.AreEqual(
                (RunErrorCodes.NoTestProject, "This folder has no test project, so a clean-up can't be checked: AQueen checks that the code still works by running the folder's tests with dotnet test. Add a test project first."),
                refusal);
        }

        [TestMethod]
        public void CleanUp_WithARootTestProjectWithoutATestsFolder_IsRefused_ButAFixIsNot()
        {
            // Arrange
            File.WriteAllText(Path.Combine(_dir, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
            Add("CalcTests.cs");

            // Act
            var cleanUp = RunFacade.StartFolderRefusal(_dir, TaskKind.Refactor, RunMode.Governed, featureTasksEnabled: true);
            var fix = RunFacade.StartFolderRefusal(_dir, TaskKind.FixBug, RunMode.Governed, featureTasksEnabled: true);

            // Assert
            Assert.AreEqual(
                (RunErrorCodes.NoTestProject, "This folder's test project has no tests/ folder, so its tests can't be kept apart from the code to clean up. Move the tests into a tests/ folder or a separate test project, or choose Fix a bug."),
                cleanUp);
            Assert.IsNull(fix);
        }

        // "" adds nothing, a trailing / adds a folder, anything else an empty file.
        private void Add(string entry)
        {
            if (entry.Length == 0)
            {
                return;
            }
            var path = Path.Combine(_dir, entry.TrimEnd('/'));
            if (entry.EndsWith('/'))
            {
                Directory.CreateDirectory(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, string.Empty);
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AQueenApp.slnx")))
            {
                dir = dir.Parent;
            }
            return dir?.FullName ?? throw new InvalidOperationException("Could not locate AQueenApp repo root from test base directory.");
        }
    }
}
