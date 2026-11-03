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
    // AB#824: AddRunStopReason applied to a database at the previous migration keeps its runs,
    // leaves their stop reason null (unknown; nothing is guessed from the Error text), and the
    // column then round-trips the enum as its member name; Down drops only the column.
    [TestClass]
    public class AddRunStopReasonMigrationTests
    {
        private const string PreviousMigration = "20261102033749_AddHostMetadata";
        private const string LegacyRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR2";

        private static readonly DateTimeOffset CreatedAt = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        private string _dbPath;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-migration-stopreason-{Guid.NewGuid():N}.db");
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
            Assert.AreEqual(1, ColumnCount(context, "StopReason"));
        }

        [TestMethod]
        public void Migrate_FromAddHostMetadata_KeepsAStoppedRun_WithANullStopReason_ThenRoundTripsTheEnum()
        {
            // Arrange — the previous schema with an owner-stopped run in it.
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
                context.Database.ExecuteSql(
                    $"INSERT INTO Run (RunId, Goal, WorkingDir, Status, CreatedAt, Mode, Error) VALUES ({LegacyRunId}, {"legacy goal"}, {"wd"}, {"Stopped"}, {CreatedAt}, {"Governed"}, {RunInterruption.StoppedReason})");
            }

            // Act
            using (var context = new AQueenContext(_options))
            {
                context.Database.Migrate();
            }

            // Assert — the old row reads back, its reason unknown; Error is untouched.
            var factory = new FileContextFactory(_options);
            var index = new EfRunIndex(factory, TimeProvider.System);
            var legacy = index.Get(LegacyRunId);
            Assert.AreEqual(RunStatus.Stopped, legacy.Status, "the existing run must survive the migration");
            Assert.AreEqual(RunInterruption.StoppedReason, legacy.Error);
            Assert.IsNull(legacy.StopReason, "no reason is derived from an old row's Error text");

            var runId = index.Register("goal", "wd").RunId;
            Assert.IsTrue(index.Fail(runId, "boom", RunStopReason.WorkingDirRefused));
            Assert.AreEqual(RunStopReason.WorkingDirRefused, index.Get(runId).StopReason);
            using var read = factory.CreateDbContext();
            Assert.AreEqual(
                nameof(RunStopReason.WorkingDirRefused),
                read.Database.SqlQuery<string>($"SELECT StopReason AS Value FROM Run WHERE RunId = {runId}").Single());
        }

        [TestMethod]
        public void MigrateDown_ToAddHostMetadata_DropsOnlyTheStopReason_AndKeepsTheRuns()
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            var index = new EfRunIndex(factory, TimeProvider.System);
            var runId = index.Register("goal", "wd").RunId;
            Assert.IsTrue(index.MarkStopped(runId, RunInterruption.StoppedReason, RunStopReason.Owner));

            // Act
            using (var context = factory.CreateDbContext())
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            using (var context = factory.CreateDbContext())
            {
                Assert.AreEqual(0, ColumnCount(context, "StopReason"));
                Assert.AreEqual(1, ColumnCount(context, "ResumeCount"), "Down keeps the earlier columns");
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
