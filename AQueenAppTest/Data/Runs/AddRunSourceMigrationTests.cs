using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Types.Enums;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // AB#836: the AddRunSource migration applied to a database created by the previous
    // migration keeps its run rows and reads them back with no source; a new run stores
    // its source as the enum name, and Down drops the column without losing runs.
    [TestClass]
    public class AddRunSourceMigrationTests
    {
        private const string PreviousMigration = "20261019204553_AddProjects";
        private const string LegacyRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-migration-source-{Guid.NewGuid():N}.db");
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
        public void Migrate_FromAddProjects_KeepsExistingRunsWithNoSource()
        {
            // Arrange — the pre-AB#836 schema with one run already in it.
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
            var index = new EfRunIndex(new FileContextFactory(_options), TimeProvider.System);
            var legacy = index.Get(LegacyRunId);
            Assert.IsNotNull(legacy, "the existing run must survive the migration");
            Assert.AreEqual(RunStatus.Succeeded, legacy.Status);
            Assert.AreEqual("chan", legacy.ChannelId);
            Assert.IsNull(legacy.Source);
        }

        [TestMethod]
        public void Register_WithASource_StoresItAsTheEnumName()
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            // Act
            var runId = new EfRunIndex(factory, TimeProvider.System)
                .Register("goal", "wd", channelId: "chan", source: RunSource.Telegram).RunId;

            // Assert
            Assert.AreEqual(RunSource.Telegram, new EfRunIndex(factory, TimeProvider.System).Get(runId).Source);
            using var check = factory.CreateDbContext();
            Assert.AreEqual(
                "Telegram",
                check.Database.SqlQuery<string>($"SELECT Source AS Value FROM Run WHERE RunId = {runId}").Single());
        }

        [TestMethod]
        public void MigrateDown_ToAddProjects_DropsTheColumnAndKeepsRuns()
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            var runId = new EfRunIndex(factory, TimeProvider.System)
                .Register("dashboard goal", "wd", source: RunSource.Dashboard).RunId;

            // Act
            using (var context = factory.CreateDbContext())
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            using (var context = factory.CreateDbContext())
            {
                Assert.AreEqual(
                    "dashboard goal",
                    context.Database.SqlQuery<string>($"SELECT Goal AS Value FROM Run WHERE RunId = {runId}").Single());
                Assert.AreEqual(
                    0,
                    context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info('Run') WHERE name = 'Source'").Single(),
                    "Down must drop Run.Source");
            }

            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            Assert.IsNull(new EfRunIndex(factory, TimeProvider.System).Get(runId).Source, "Up again: the run is back with no source");
        }

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
