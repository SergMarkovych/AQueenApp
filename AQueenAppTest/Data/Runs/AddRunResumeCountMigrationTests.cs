using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // AB#882: AddRunResumeCount applied to a database at the previous migration keeps its runs
    // and gives each a resume count of 0, which TryCountResume then counts up to the cap and no
    // further; Down drops only the column.
    [TestClass]
    public class AddRunResumeCountMigrationTests
    {
        private const string PreviousMigration = "20261028222449_AddRunTaskKind";
        private const string LegacyRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private static readonly DateTimeOffset CreatedAt = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        private string _dbPath;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-migration-resume-{Guid.NewGuid():N}.db");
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
            Assert.AreEqual(1, ColumnCount(context, "ResumeCount"));
        }

        [TestMethod]
        public void Migrate_FromAddRunTaskKind_KeepsExistingRunsWithAResumeCountOfZero_ThatCountsUpToTheCap()
        {
            // Arrange — the previous schema with an interrupted run in it.
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
                context.Database.ExecuteSql(
                    $"INSERT INTO Run (RunId, Goal, WorkingDir, Status, CreatedAt, Mode, Error) VALUES ({LegacyRunId}, {"legacy goal"}, {"wd"}, {"Stopped"}, {CreatedAt}, {"Governed"}, {RunInterruption.InterruptedReason})");
            }

            // Act
            using (var context = new AQueenContext(_options))
            {
                context.Database.Migrate();
            }

            // Assert
            var index = new EfRunIndex(new FileContextFactory(_options), TimeProvider.System);
            var run = index.Get(LegacyRunId);
            Assert.AreEqual(RunStatus.Stopped, run.Status, "the existing run must survive the migration");
            Assert.AreEqual(0, run.ResumeCount, "an existing run has not been counted yet");
            Assert.IsTrue(index.TryCountResume(LegacyRunId, 2));
            Assert.IsTrue(index.TryCountResume(LegacyRunId, 2));
            Assert.IsFalse(index.TryCountResume(LegacyRunId, 2), "the count never passes the cap");
            Assert.AreEqual(2, index.Get(LegacyRunId).ResumeCount);
            Assert.IsFalse(index.TryCountResume("01HV0M5W2K7Z3PXY7ZB9C0NTZZ", 2), "an unknown run is not counted");
        }

        [TestMethod]
        public void MigrateDown_ToAddRunTaskKind_DropsOnlyTheResumeCount_AndKeepsTheRuns()
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            var index = new EfRunIndex(factory, TimeProvider.System);
            var runId = index.Register("goal", "wd").RunId;
            Assert.IsTrue(index.TryCountResume(runId, 5));

            // Act
            using (var context = factory.CreateDbContext())
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            using (var context = factory.CreateDbContext())
            {
                Assert.AreEqual(0, ColumnCount(context, "ResumeCount"));
                Assert.AreEqual(1, ColumnCount(context, "Kind"), "Down keeps the earlier columns");
                Assert.AreEqual(1, context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM Run WHERE RunId = {runId}").Single());
            }
        }

        private static int ColumnCount(AQueenContext context, string column)
            => context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info('Run') WHERE name = {column}").Single();

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
