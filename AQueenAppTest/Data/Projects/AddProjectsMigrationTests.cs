using AQueen.App.Data;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Projects
{
    // AB#821: the AddProjects migration applied to a database created by the previous
    // migration (the shape every existing aqueen.db has) keeps its run rows, reads
    // them back with no project, and leaves the Project table usable.
    [TestClass]
    public class AddProjectsMigrationTests
    {
        private const string PreviousMigration = "20260701021719_AddRunChannelId";
        private const string LegacyRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-migration-{Guid.NewGuid():N}.db");
            _options = new DbContextOptionsBuilder<AQueenContext>()
                .UseSqlite($"Data Source={_dbPath}")
                .Options;
        }

        [TestCleanup]
        public void Cleanup()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                File.Delete(_dbPath);
            }
            catch (IOException)
            {
                // Best-effort cleanup; a leaked temp db file is harmless.
            }
        }

        [TestMethod]
        public void Migrate_FromAddRunChannelId_KeepsExistingRunsWithNoProject()
        {
            // Arrange — the pre-AB#821 schema with one run already in it.
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
                var createdAt = DateTimeOffset.Parse("2026-10-01T12:00:00Z");
                context.Database.ExecuteSql(
                    $"INSERT INTO Run (RunId, Goal, WorkingDir, Status, CreatedAt, Mode, ChannelId) VALUES ({LegacyRunId}, {"legacy goal"}, {"wd"}, {"Succeeded"}, {createdAt}, {"Governed"}, {"chan"})");
            }

            // Act
            using (var context = new AQueenContext(_options))
            {
                context.Database.Migrate();
            }

            // Assert
            var factory = new FileContextFactory(_options);
            var run = new EfRunIndex(factory, TimeProvider.System).Get(LegacyRunId);
            Assert.IsNotNull(run, "the existing run must survive the migration");
            Assert.AreEqual("legacy goal", run.Goal);
            Assert.AreEqual(RunStatus.Succeeded, run.Status);
            Assert.AreEqual("chan", run.ChannelId);
            Assert.IsNull(run.ProjectId);

            var store = new EfProjectStore(factory, TimeProvider.System);
            var created = store.Create(new ProjectDraft("Alpha", "wd", ProjectWorkingDir.Normalize("wd"), null, default));
            Assert.AreEqual(ProjectWriteStatus.Saved, created.Status);
            Assert.AreEqual(1, store.GetAll().Count);
        }

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
