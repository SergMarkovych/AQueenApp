using AQueen.App.Data;
using AQueen.App.Data.Host;
using AQueen.App.Data.Runs;
using AQueen.Types.Ids;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Host
{
    // AB#888: the run-bound ledger cutover is recorded in the database on the first start of the
    // build, once: never overwritten, the same for hosts that start together, and kept across a
    // restart. Only a run row created before it may take the legacy ledger path.
    [TestClass]
    public class HostMetadataTests
    {
        private const string PreviousMigration = "20261030171708_AddRunResumeCount";

        private static readonly DateTimeOffset FirstStart = new(2026, 11, 2, 3, 0, 0, TimeSpan.Zero);

        private string _dbPath;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-hostmeta-{Guid.NewGuid():N}.db");
            _options = new DbContextOptionsBuilder<AQueenContext>().UseSqlite($"Data Source={_dbPath}").Options;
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
        public void Cutover_IsWrittenOnce_AndSurvivesARestart()
        {
            // Arrange
            MigrateToLatest();
            var first = LedgerRunBoundCutover.EnsureRecorded(new EfHostMetadataStore(new ContextFactory(_options), TimeProvider.System), new FixedClock(FirstStart));

            // Act — a restart: a new factory and store, a later clock.
            SqliteConnection.ClearAllPools();
            var afterRestart = LedgerRunBoundCutover.EnsureRecorded(
                new EfHostMetadataStore(new ContextFactory(_options), TimeProvider.System), new FixedClock(FirstStart.AddDays(3)));

            // Assert
            Assert.AreEqual(FirstStart, first);
            Assert.AreEqual(FirstStart, afterRestart, "the recorded cutover is never overwritten");
            Assert.AreEqual(1, CutoverRows());
        }

        [TestMethod]
        public async Task ConcurrentFirstStarts_RecordASingleValue()
        {
            // Arrange — eight hosts on one database, each with its own clock.
            MigrateToLatest();
            var starts = Enumerable.Range(0, 8)
                .Select(i => Task.Run(() => LedgerRunBoundCutover.EnsureRecorded(
                    new EfHostMetadataStore(new ContextFactory(_options), TimeProvider.System), new FixedClock(FirstStart.AddMinutes(i)))))
                .ToArray();

            // Act
            var seen = await Task.WhenAll(starts).ConfigureAwait(false);

            // Assert
            Assert.HasCount(1, seen.Distinct().ToList(), "every host sees the one value that won");
            Assert.AreEqual(1, CutoverRows());
        }

        [TestMethod]
        public void Migrate_FromAddRunResumeCount_KeepsRuns_AndAddsHostMetadata()
        {
            // Arrange — an existing database one migration behind, with a run on it.
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            var runId = new EfRunIndex(new ContextFactory(_options), TimeProvider.System).Register("goal", "wd").RunId;

            // Act
            MigrateToLatest();
            var cutover = LedgerRunBoundCutover.EnsureRecorded(new EfHostMetadataStore(new ContextFactory(_options), TimeProvider.System), new FixedClock(FirstStart));

            // Assert
            Assert.IsNotNull(new EfRunIndex(new ContextFactory(_options), TimeProvider.System).Get(runId), "the existing run survives the migration");
            Assert.AreEqual(FirstStart, cutover);
        }

        [TestMethod]
        public void Migrate_Down_DropsOnlyHostMetadata()
        {
            // Arrange
            MigrateToLatest();
            var runId = new EfRunIndex(new ContextFactory(_options), TimeProvider.System).Register("goal", "wd").RunId;

            // Act
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            Assert.IsNotNull(new EfRunIndex(new ContextFactory(_options), TimeProvider.System).Get(runId));
            Assert.AreEqual(0, TableCount("HostMetadata"));
        }

        [TestMethod]
        public void Cutover_ThatDoesNotParse_FailsLoud()
        {
            // Arrange
            var store = new InMemoryHostMetadataStore();
            store.GetOrAdd(LedgerRunBoundCutover.Key, "not a timestamp");

            // Act + Assert
            Assert.ThrowsExactly<InvalidOperationException>(() => LedgerRunBoundCutover.EnsureRecorded(store, new FixedClock(FirstStart)));
        }

        [TestMethod]
        [DataRow(-1, true)]
        [DataRow(0, false)]
        [DataRow(1, false)]
        public void Gate_AllowsLegacyOnlyForARowCreatedBeforeTheCutover(int minutesFromCutover, bool allowed)
        {
            // Arrange
            var index = new InMemoryRunIndex(new FixedClock(FirstStart.AddMinutes(minutesFromCutover)));
            var runId = Ulid.Parse(index.Register("goal", "wd").RunId);
            var gate = new RunIndexLegacyLedgerGate(index, new InMemoryHostMetadataStore(), new FixedClock(FirstStart));

            // Act + Assert
            Assert.AreEqual(allowed, gate.AllowsLegacy(runId));
            Assert.IsFalse(gate.AllowsLegacy(Ulid.New()), "a run with no row never takes the legacy path");
        }

        private void MigrateToLatest()
        {
            using var context = new AQueenContext(_options);
            context.Database.Migrate();
        }

        private int CutoverRows()
        {
            using var context = new AQueenContext(_options);
            return context.HostMetadata.Count(x => x.Key == LedgerRunBoundCutover.Key);
        }

        private int TableCount(string table)
        {
            using var connection = new SqliteConnection($"Data Source={_dbPath}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
            command.Parameters.AddWithValue("$name", table);
            return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        private sealed class ContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }

        private sealed class FixedClock(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }
    }
}
