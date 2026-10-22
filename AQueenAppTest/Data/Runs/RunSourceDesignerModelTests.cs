using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Types.Enums;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // AB#846: AddRunSource is timestamped before AddRunBinding and AddInboxReceipt but merged
    // after them, so their Designer target models lacked Run.Source. EF's SQLite table
    // rebuild (a Down's DropColumn, AlterColumn, ...) recreates Run from that model and would
    // silently drop the column. Every migration from AddRunSource on must carry Run.Source.
    [TestClass]
    public class RunSourceDesignerModelTests
    {
        private const string AddRunSource = "20261020223123_AddRunSource";
        private const string RunEntity = "AQueen.App.Data.Runs.RunEntity";

        private string _dbPath;
        private DbContextOptions<AQueenContext> _options;

        public static IEnumerable<object[]> MigrationsAfterAddRunSource
            => MigrationIds().Where(id => string.CompareOrdinal(id, AddRunSource) > 0).Select(id => new object[] { id });

        public static IEnumerable<object[]> MigrationsFromAddRunSource
            => MigrationIds().Where(id => string.CompareOrdinal(id, AddRunSource) >= 0).Select(id => new object[] { id });

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-designer-{Guid.NewGuid():N}.db");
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
        public void MigrationsAfterAddRunSource_AreFound()
        {
            // Assert — guards the data sources below against an empty (vacuous) run.
            CollectionAssert.IsSubsetOf(
                new[] { "20261020223927_AddRunBinding", "20261021011425_AddInboxReceipt" },
                MigrationsAfterAddRunSource.Select(row => (string)row[0]).ToList());
        }

        [TestMethod]
        [DynamicData(nameof(MigrationsFromAddRunSource))]
        public void TargetModel_HasRunSource_MatchingTheModelSnapshot(string migrationId)
        {
            // Arrange
            using var context = new AQueenContext(_options);
            var assembly = context.GetService<IMigrationsAssembly>();
            var expected = assembly.ModelSnapshot.Model.FindEntityType(RunEntity).FindProperty("Source");

            // Act
            var actual = TargetModel(context, migrationId).FindEntityType(RunEntity).FindProperty("Source");

            // Assert
            Assert.IsNotNull(actual, $"{migrationId}'s target model must include Run.Source.");
            Assert.AreEqual(expected.ClrType, actual.ClrType);
            Assert.AreEqual(expected.IsNullable, actual.IsNullable);
            Assert.AreEqual(expected.GetMaxLength(), actual.GetMaxLength());
            Assert.AreEqual(expected.GetColumnType(), actual.GetColumnType());
        }

        // The hazard itself: a table rebuild of Run generated from the migration's target model
        // (what EF emits for a SQLite DropColumn in a Down) keeps existing Source data.
        [TestMethod]
        [DynamicData(nameof(MigrationsFromAddRunSource))]
        public void TableRebuild_FromTheTargetModel_PreservesRunSource(string migrationId)
        {
            // Arrange — the schema at this migration, one run with a Source, and a column to drop.
            string runId;
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(migrationId);
                context.Database.ExecuteSqlRaw("ALTER TABLE \"Run\" ADD COLUMN \"RebuildProbe\" TEXT NULL;");
            }

            runId = Ulid();
            using (var context = new AQueenContext(_options))
            {
                context.Database.ExecuteSql(
                    $"INSERT INTO Run (RunId, Goal, WorkingDir, Status, CreatedAt, Mode, Source) VALUES ({runId}, {"goal"}, {"wd"}, {"Running"}, {DateTimeOffset.UnixEpoch}, {"Governed"}, {"Telegram"})");
            }

            // Act
            using (var context = new AQueenContext(_options))
            {
                var model = context.GetService<IModelRuntimeInitializer>().Initialize(TargetModel(context, migrationId), designTime: true);
                var commands = context.GetService<IMigrationsSqlGenerator>()
                    .Generate([new DropColumnOperation { Table = "Run", Name = "RebuildProbe" }], model);
                Assert.IsTrue(commands.Any(c => c.CommandText.Contains("ef_temp_Run", StringComparison.Ordinal)), "DropColumn must take the table-rebuild path.");
                foreach (var command in commands)
                {
                    context.Database.ExecuteSqlRaw(command.CommandText);
                }
            }

            // Assert
            using (var context = new AQueenContext(_options))
            {
                Assert.AreEqual(1, ColumnCount(context, "Run", "Source"), $"A rebuild from {migrationId}'s model must keep the Source column.");
                Assert.AreEqual("Telegram", context.Database.SqlQuery<string>($"SELECT Source AS Value FROM Run WHERE RunId = {runId}").Single());
            }
        }

        // Down then Up across each migration after AddRunSource keeps a run's Source.
        [TestMethod]
        [DynamicData(nameof(MigrationsAfterAddRunSource))]
        public void DownUpRoundTrip_PreservesRunSource(string migrationId)
        {
            // Arrange
            var factory = new FileContextFactory(_options);
            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            var runId = new EfRunIndex(factory, TimeProvider.System).Register("goal", "wd", source: RunSource.Telegram).RunId;
            var previous = MigrationIds().Last(id => string.CompareOrdinal(id, migrationId) < 0);

            // Act
            using (var context = factory.CreateDbContext())
            {
                context.GetService<IMigrator>().Migrate(previous);
            }

            using (var context = factory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            // Assert
            Assert.AreEqual(RunSource.Telegram, new EfRunIndex(factory, TimeProvider.System).Get(runId).Source,
                $"Down of {migrationId} and Up again must keep Run.Source.");
        }

        private static IModel TargetModel(AQueenContext context, string migrationId)
        {
            var assembly = context.GetService<IMigrationsAssembly>();
            return assembly.CreateMigration(assembly.Migrations[migrationId], context.Database.ProviderName).TargetModel;
        }

        private static IReadOnlyList<string> MigrationIds()
        {
            using var context = new AQueenContext(new DbContextOptionsBuilder<AQueenContext>().UseSqlite("Data Source=:memory:").Options);
            return [.. context.GetService<IMigrationsAssembly>().Migrations.Keys.Order(StringComparer.Ordinal)];
        }

        private static string Ulid() => AQueen.Types.Ids.Ulid.New().Value;

        private static int ColumnCount(AQueenContext context, string table, string column)
            => context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info({table}) WHERE name = {column}").Single();

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
