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
    // ADR-0021 phase 1: AddRunBinding applied to a database at the previous migration
    // (the shape every existing aqueen.db has) keeps its runs and adds a usable
    // RunBinding table; Down drops only that table.
    [TestClass]
    public class AddRunBindingMigrationTests
    {
        private const string PreviousMigration = "20261019204553_AddProjects";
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
        public void Migrate_FromAddProjects_KeepsExistingRuns_AndBindingsWork()
        {
            // Arrange — the pre-ADR-0021 schema with one run already in it.
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
                var createdAt = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
                context.Database.ExecuteSql(
                    $"INSERT INTO Run (RunId, Goal, WorkingDir, Status, CreatedAt, Mode, ChannelId) VALUES ({LegacyRunId}, {"legacy goal"}, {"wd"}, {"Running"}, {createdAt}, {"Governed"}, {"chan"})");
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
            Assert.AreEqual(RunStatus.Running, run.Status);
            Assert.AreEqual("chan", run.ChannelId);

            var bindings = new EfRunBindingStore(factory, TimeProvider.System);
            Assert.AreEqual(0, bindings.GetAwaitingCompletionNotice().Count, "an upgraded database starts with no bindings");
            bindings.Bind(LegacyRunId, "chan");
            bindings.SetTopic(LegacyRunId, 7);
            Assert.AreEqual(7, bindings.Get(LegacyRunId).ThreadId);
        }

        [TestMethod]
        public void Migrate_FreshDatabase_CreatesTheRunBindingTable()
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
                Assert.AreEqual(1, TableCount(context, "RunBinding"));
            }
        }

        [TestMethod]
        public void MigrateDown_ToAddProjects_DropsOnlyTheRunBindingTable()
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            var runId = new EfRunIndex(factory, TimeProvider.System).Register("goal", "wd", channelId: "chan").RunId;
            new EfRunBindingStore(factory, TimeProvider.System).Bind(runId, "chan");

            // Act
            using (var context = factory.CreateDbContext())
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            using (var context = factory.CreateDbContext())
            {
                Assert.AreEqual(0, TableCount(context, "RunBinding"), "Down must drop the RunBinding table");
                Assert.AreEqual(
                    "goal",
                    context.Database.SqlQuery<string>($"SELECT Goal AS Value FROM Run WHERE RunId = {runId}").Single());
            }
        }

        private static int TableCount(AQueenContext context, string table)
            => context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name = {table}").Single();

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
