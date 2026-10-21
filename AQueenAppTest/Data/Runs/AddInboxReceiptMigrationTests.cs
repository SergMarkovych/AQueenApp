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
    // ADR-0021 phase 2: AddInboxReceipt applied to a database at the previous migration
    // (the shape every existing aqueen.db has) keeps its runs and bindings and adds a
    // usable InboxReceipt table; Down drops only that table.
    [TestClass]
    public class AddInboxReceiptMigrationTests
    {
        private const string PreviousMigration = "20261021003504_AddProjectDefaultRiskHint";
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
        public void Migrate_FromAddProjectDefaultRiskHint_KeepsRunsAndBindings_AndReceiptsWork()
        {
            // Arrange — the pre-phase-2 schema with a bound run already in it.
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
                var createdAt = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
                context.Database.ExecuteSql(
                    $"INSERT INTO Run (RunId, Goal, WorkingDir, Status, CreatedAt, Mode, ChannelId) VALUES ({LegacyRunId}, {"legacy goal"}, {"wd"}, {"Running"}, {createdAt}, {"Governed"}, {"chan"})");
                context.Database.ExecuteSql(
                    $"INSERT INTO RunBinding (RunId, ChannelId, ThreadId, BoundAt) VALUES ({LegacyRunId}, {"chan"}, {7}, {createdAt})");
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
            Assert.AreEqual(7, new EfRunBindingStore(factory, TimeProvider.System).Get(LegacyRunId).ThreadId);

            var receipts = new EfInboxReceiptStore(factory, TimeProvider.System);
            var messageId = Guid.NewGuid();
            Assert.IsFalse(receipts.Exists(messageId), "an upgraded database starts with no receipts");
            Assert.IsTrue(receipts.TryRecord(messageId, InboxReceiptKind.Answer, LegacyRunId));
            Assert.IsFalse(receipts.TryRecord(messageId, InboxReceiptKind.Answer, LegacyRunId), "the primary key refuses a second receipt");
        }

        [TestMethod]
        public void Migrate_FreshDatabase_CreatesTheInboxReceiptTable()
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
                Assert.AreEqual(1, TableCount(context, "InboxReceipt"));
            }

            var factory = new FileContextFactory(_options);
            var messageId = Guid.NewGuid();
            var runId = new EfRunIndex(factory, TimeProvider.System).Register("goal", "wd", inboxMessageId: messageId).RunId;
            Assert.AreEqual(runId, new EfInboxReceiptStore(factory, TimeProvider.System).Get(messageId).RunId);
        }

        [TestMethod]
        public void MigrateDown_ToAddProjectDefaultRiskHint_DropsOnlyTheInboxReceiptTable()
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            var runId = new EfRunIndex(factory, TimeProvider.System).Register("goal", "wd", channelId: "chan", inboxMessageId: Guid.NewGuid()).RunId;
            new EfRunBindingStore(factory, TimeProvider.System).Bind(runId, "chan");

            // Act
            using (var context = factory.CreateDbContext())
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            using (var context = factory.CreateDbContext())
            {
                Assert.AreEqual(0, TableCount(context, "InboxReceipt"), "Down must drop the InboxReceipt table");
                Assert.AreEqual(1, TableCount(context, "RunBinding"), "Down must keep the phase 1 table");
                Assert.AreEqual(
                    "goal",
                    context.Database.SqlQuery<string>($"SELECT Goal AS Value FROM Run WHERE RunId = {runId}").Single());
                Assert.AreEqual(
                    "chan",
                    context.Database.SqlQuery<string>($"SELECT ChannelId AS Value FROM RunBinding WHERE RunId = {runId}").Single());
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
