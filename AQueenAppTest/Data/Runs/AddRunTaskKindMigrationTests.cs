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
    // ADR-0025: the AddRunTaskKind migration applies on a fresh SQLite database, keeps the runs of
    // a database created by the previous migration and reads them back as FixBug; a new run stores
    // its kind as the enum name, and Down drops the column without losing runs.
    [TestClass]
    public class AddRunTaskKindMigrationTests
    {
        private const string PreviousMigration = "20261028042627_AddRunShipState";
        private const string LegacyRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-migration-kind-{Guid.NewGuid():N}.db");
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
        public void Migrate_FreshDatabase_AppliesEveryMigrationAndLeavesNoModelChanges()
        {
            // Arrange
            using var context = new AQueenContext(_options);

            // Act
            context.Database.Migrate();

            // Assert
            Assert.AreEqual(0, context.Database.GetPendingMigrations().Count());
            Assert.IsFalse(context.Database.HasPendingModelChanges(), "the model snapshot must match the model");
            Assert.AreEqual(
                1,
                context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info('Run') WHERE name = 'Kind'").Single());
        }

        [TestMethod]
        public void Migrate_FromAddRunShipState_KeepsExistingRunsAsFixBug()
        {
            // Arrange
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
                var createdAt = DateTimeOffset.Parse("2026-10-01T12:00:00Z");
                context.Database.ExecuteSql(
                    $"INSERT INTO Run (RunId, Goal, WorkingDir, Status, CreatedAt, Mode) VALUES ({LegacyRunId}, {"legacy goal"}, {"wd"}, {"Succeeded"}, {createdAt}, {"Governed"})");
            }

            // Act
            using (var context = new AQueenContext(_options))
            {
                context.Database.Migrate();
            }

            // Assert
            var legacy = new EfRunIndex(new FileContextFactory(_options), TimeProvider.System).Get(LegacyRunId);
            Assert.IsNotNull(legacy, "the existing run must survive the migration");
            Assert.AreEqual(RunStatus.Succeeded, legacy.Status);
            Assert.AreEqual(TaskKind.FixBug, legacy.Kind);
        }

        [TestMethod]
        public void Register_AddFeature_StoresItAsTheEnumName()
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            // Act
            var runId = new EfRunIndex(factory, TimeProvider.System).Register("goal", "wd", kind: TaskKind.AddFeature).RunId;

            // Assert
            Assert.AreEqual(TaskKind.AddFeature, new EfRunIndex(factory, TimeProvider.System).Get(runId).Kind);
            using var check = factory.CreateDbContext();
            Assert.AreEqual(
                "AddFeature",
                check.Database.SqlQuery<string>($"SELECT Kind AS Value FROM Run WHERE RunId = {runId}").Single());
        }

        [TestMethod]
        public void MigrateDown_ToAddRunShipState_DropsTheColumnAndKeepsRuns()
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            var runId = new EfRunIndex(factory, TimeProvider.System).Register("feature goal", "wd", kind: TaskKind.AddFeature).RunId;

            // Act
            using (var context = factory.CreateDbContext())
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            using (var context = factory.CreateDbContext())
            {
                Assert.AreEqual(
                    "feature goal",
                    context.Database.SqlQuery<string>($"SELECT Goal AS Value FROM Run WHERE RunId = {runId}").Single());
                Assert.AreEqual(
                    0,
                    context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info('Run') WHERE name = 'Kind'").Single(),
                    "Down must drop Run.Kind");
            }
        }

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
