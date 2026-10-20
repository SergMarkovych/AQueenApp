using AQueen.App.Data;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.Tests.Business.Run;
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
            var created = store.Create(new ProjectDraft("Alpha", Path.GetTempPath(), StubWorkingDirPolicy.Unconfigured.ResolveRealPath(Path.GetTempPath()), null, default));
            Assert.AreEqual(ProjectWriteStatus.Saved, created.Status);
            Assert.AreEqual(1, store.GetAll().Count);
        }

        [TestMethod]
        public void MigrateDown_ToAddRunChannelId_KeepsRunsThroughTheRunTableRebuild()
        {
            // Arrange — the AB#821 schema with a run started for a project. SQLite cannot
            // drop a column in place, so Down rebuilds the Run table.
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            var runId = new EfRunIndex(factory, TimeProvider.System)
                .Register("project goal", "wd", channelId: "chan", projectId: LegacyRunId).RunId;

            // Act
            using (var context = factory.CreateDbContext())
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            using (var context = factory.CreateDbContext())
            {
                Assert.AreEqual(
                    "project goal",
                    context.Database.SqlQuery<string>($"SELECT Goal AS Value FROM Run WHERE RunId = {runId}").Single());
                Assert.AreEqual(
                    "chan",
                    context.Database.SqlQuery<string>($"SELECT ChannelId AS Value FROM Run WHERE RunId = {runId}").Single());
                Assert.AreEqual(
                    0,
                    context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info('Run') WHERE name = 'ProjectId'").Single(),
                    "Down must drop Run.ProjectId");
                Assert.AreEqual(
                    0,
                    context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name = 'Project'").Single(),
                    "Down must drop the Project table");
            }

            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            Assert.IsNull(new EfRunIndex(factory, TimeProvider.System).Get(runId).ProjectId, "Up again: the run is back with no project");
        }

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
