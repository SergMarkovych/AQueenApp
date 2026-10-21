using AQueen.App.Data;
using AQueen.App.Data.Projects;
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
    // ADR-0021 phase 3: AddRunPause applied to a database at the previous migration (the
    // shape every existing aqueen.db has) keeps its runs, projects, bindings and receipts and
    // adds usable pause columns; Down ends a still-Paused run as an expired pause (an older
    // binary cannot read the status) and drops only the new columns.
    [TestClass]
    public class AddRunPauseMigrationTests
    {
        private const string PreviousMigration = "20261021011425_AddInboxReceipt";
        private const string LegacyRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";
        private const string LegacyProjectId = "01HV0M5W2K7Z3PXY7ZB9C0NTP1";

        private static readonly DateTimeOffset CreatedAt = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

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
        public void Migrate_FromAddInboxReceipt_KeepsExistingRows_AndARunCanPauseAndResume()
        {
            // Arrange — the pre-phase-3 schema with a running run, a project and a receipt.
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
                context.Database.ExecuteSql(
                    $"INSERT INTO Run (RunId, Goal, WorkingDir, Status, CreatedAt, Mode, ChannelId) VALUES ({LegacyRunId}, {"legacy goal"}, {"wd"}, {"Running"}, {CreatedAt}, {"Governed"}, {"chan"})");
                context.Database.ExecuteSql(
                    $"INSERT INTO Project (Id, Name, WorkingDir, NormalizedWorkingDir, DefaultRunMode, CreatedAt, Archived) VALUES ({LegacyProjectId}, {"legacy"}, {"wd"}, {"wd"}, {"Governed"}, {CreatedAt}, {false})");
                context.Database.ExecuteSql(
                    $"INSERT INTO RunBinding (RunId, ChannelId, ThreadId, BoundAt) VALUES ({LegacyRunId}, {"chan"}, {7}, {CreatedAt})");
            }

            // Act
            using (var context = new AQueenContext(_options))
            {
                context.Database.Migrate();
            }

            // Assert
            var factory = new FileContextFactory(_options);
            var index = new EfRunIndex(factory, TimeProvider.System);
            var run = index.Get(LegacyRunId);
            Assert.AreEqual(RunStatus.Running, run.Status, "the existing run must survive the migration");
            Assert.IsNull(run.Pause);
            var project = new EfProjectStore(factory, TimeProvider.System).Get(LegacyProjectId);
            Assert.IsNotNull(project);
            Assert.IsNull(project.PauseTtlDays, "an existing project takes the default pause TTL");
            Assert.AreEqual(7, new EfRunBindingStore(factory, TimeProvider.System).Get(LegacyRunId).ThreadId);

            var pause = new RunPause(4, "which db?", CreatedAt, CreatedAt.AddDays(7), "tree");
            Assert.IsTrue(index.MarkPaused(LegacyRunId, pause));
            Assert.AreEqual(pause, index.Get(LegacyRunId).Pause);
            Assert.IsTrue(index.ResumePaused(LegacyRunId));
            Assert.AreEqual(RunStatus.Pending, index.Get(LegacyRunId).Status);
            Assert.IsNotNull(index.Get(LegacyRunId).ResumedAt, "a resume is stamped");
            var bindings = new EfRunBindingStore(factory, TimeProvider.System);
            bindings.MarkPauseNotified(LegacyRunId);
            Assert.IsNotNull(bindings.Get(LegacyRunId).PauseNotifiedAt);
        }

        [TestMethod]
        public void Migrate_FreshDatabase_HasNoPendingMigration_AndStoresAProjectPauseTtl()
        {
            // Act
            using (var context = new AQueenContext(_options))
            {
                context.Database.Migrate();
            }

            // Assert
            using (var context = new AQueenContext(_options))
            {
                Assert.AreEqual(0, context.Database.GetPendingMigrations().Count());
            }

            var factory = new FileContextFactory(_options);
            var saved = new EfProjectStore(factory, TimeProvider.System)
                .Create(new ProjectDraft("p", "wd", "wd", null, RunMode.Governed, PauseTtlDays: 3));
            Assert.AreEqual(3, new EfProjectStore(factory, TimeProvider.System).Get(saved.Project.ProjectId).PauseTtlDays);
        }

        [TestMethod]
        public void MigrateDown_ToAddInboxReceipt_EndsAPausedRunAsExpired_AndDropsOnlyThePauseColumns()
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            var index = new EfRunIndex(factory, TimeProvider.System);
            var pausedId = index.Register("paused goal", "wd", channelId: "chan").RunId;
            index.MarkRunning(pausedId);
            index.MarkPaused(pausedId, new RunPause(2, "q", CreatedAt, CreatedAt.AddDays(7), "tree"));
            var runningId = index.Register("running goal", "wd", source: RunSource.Telegram).RunId;
            index.MarkRunning(runningId);

            // Act
            using (var context = factory.CreateDbContext())
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            using (var context = factory.CreateDbContext())
            {
                Assert.AreEqual("Stopped", Scalar(context, $"SELECT Status AS Value FROM Run WHERE RunId = {pausedId}"));
                Assert.AreEqual(RunInterruption.PauseExpiredReason, Scalar(context, $"SELECT Error AS Value FROM Run WHERE RunId = {pausedId}"));
                Assert.IsNotNull(Scalar(context, $"SELECT CompletedAt AS Value FROM Run WHERE RunId = {pausedId}"), "the ended pause gets an end time");
                Assert.AreEqual("Running", Scalar(context, $"SELECT Status AS Value FROM Run WHERE RunId = {runningId}"), "Down touches only Paused rows");
                Assert.AreEqual(0, ColumnCount(context, "Run", "PausedStep"));
                Assert.AreEqual(0, ColumnCount(context, "Run", "PauseExpiresAt"));
                Assert.AreEqual(0, ColumnCount(context, "Project", "PauseTtlDays"));
                Assert.AreEqual(0, ColumnCount(context, "Run", "ResumedAt"));
                Assert.AreEqual(0, ColumnCount(context, "RunBinding", "PauseNotifiedAt"));
                Assert.AreEqual(1, ColumnCount(context, "RunBinding", "CompletionNotifiedAt"), "Down keeps the phase 1 binding columns");
                Assert.AreEqual(1, ColumnCount(context, "Run", "ChannelId"), "Down keeps the earlier columns");
                Assert.AreEqual("Telegram", Scalar(context, $"SELECT Source AS Value FROM Run WHERE RunId = {runningId}"),
                    "Down keeps Run.Source, which the previous migration's model lacks (no table rebuild)");
                Assert.AreEqual(1, context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name = 'InboxReceipt'").Single());
            }
        }

        private static string Scalar(AQueenContext context, FormattableString sql)
            => context.Database.SqlQuery<string>(sql).Single();

        private static int ColumnCount(AQueenContext context, string table, string column)
            => context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info({table}) WHERE name = {column}").Single();

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
