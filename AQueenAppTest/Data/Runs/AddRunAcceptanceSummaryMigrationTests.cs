using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Types.Acceptance;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // AB#839: AddRunAcceptanceSummary on a database created by the previous migration keeps
    // its runs and reads them back with no summary (no backfill); Down drops the three columns
    // without losing runs.
    [TestClass]
    public class AddRunAcceptanceSummaryMigrationTests
    {
        private const string PreviousMigration = "20261021182018_AddRunPause";
        private const string LegacyRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-migration-verdict-{Guid.NewGuid():N}.db");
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
        public void Migrate_FromAddRunPause_KeepsExistingRunsWithNoSummary()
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
            Assert.IsNull(legacy.Acceptance);
        }

        [TestMethod]
        public void MigrateDown_ToAddRunPause_DropsTheColumnsAndKeepsRuns()
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            var index = new EfRunIndex(factory, TimeProvider.System);
            var runId = index.Register("judged goal", "wd").RunId;
            index.RecordAcceptance(runId, new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true));

            // Act
            using (var context = factory.CreateDbContext())
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            using (var context = factory.CreateDbContext())
            {
                Assert.AreEqual(
                    "judged goal",
                    context.Database.SqlQuery<string>($"SELECT Goal AS Value FROM Run WHERE RunId = {runId}").Single());
                Assert.AreEqual(
                    0,
                    context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info('Run') WHERE name IN ('Verdict', 'VerdictReason', 'EvidencePresent')").Single(),
                    "Down must drop the summary columns");
            }
        }

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
