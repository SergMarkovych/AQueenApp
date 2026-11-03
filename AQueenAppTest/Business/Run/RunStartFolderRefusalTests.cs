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
