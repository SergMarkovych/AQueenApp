using AQueen.App.Data;
using AQueen.App.Data.Projects;
using AQueen.Types.Enums;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Projects
{
    // ADR-0023 Phase 1: AddProjectDefaultRiskHint adds one nullable column with no backfill;
    // an existing project reads back with no hint, and Down drops only that column.
    [TestClass]
    public class AddProjectDefaultRiskHintMigrationTests
    {
        private const string PreviousMigration = "20261020223927_AddRunBinding";
        private const string LegacyProjectId = "01HV0M5W2K7Z3PXY7ZB9C0NPR1";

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
        public void Migrate_FromAddRunBinding_KeepsExistingProjectsWithNoHint()
        {
            // Arrange
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
                InsertLegacyProject(context);
            }

            // Act
            using (var context = new AQueenContext(_options))
            {
                context.Database.Migrate();
            }

            // Assert
            var store = new EfProjectStore(new FileContextFactory(_options), TimeProvider.System);
            var project = store.Get(LegacyProjectId);
            Assert.IsNotNull(project, "the existing project must survive the migration");
            Assert.AreEqual("Legacy", project.Name);
            Assert.AreEqual(RunMode.APrime, project.DefaultRunMode);
            Assert.IsNull(project.DefaultRiskHint, "no backfill: an existing project has no hint");

            Assert.AreEqual(ProjectWriteStatus.Saved, store.Update(LegacyProjectId, LegacyDraft(RiskClass.Low)).Status);
            Assert.AreEqual(RiskClass.Low, store.Get(LegacyProjectId).DefaultRiskHint);
        }

        [TestMethod]
        public void Migrate_FreshDatabase_CreatesTheNullableColumn()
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
                Assert.AreEqual(0, context.Database.SqlQuery<int>(
                    $"SELECT \"notnull\" AS Value FROM pragma_table_info('Project') WHERE name = 'DefaultRiskHint'").Single());
            }
        }

        [TestMethod]
        public void MigrateDown_ToAddRunBinding_DropsOnlyTheColumn()
        {
            // Arrange
            using (var context = new AQueenContext(_options))
            {
                context.Database.Migrate();
                InsertLegacyProject(context);
            }

            new EfProjectStore(new FileContextFactory(_options), TimeProvider.System).Update(LegacyProjectId, LegacyDraft(RiskClass.High));

            // Act
            using (var context = new AQueenContext(_options))
            {
                context.GetService<IMigrator>().Migrate(PreviousMigration);
            }

            // Assert
            using (var context = new AQueenContext(_options))
            {
                Assert.AreEqual(0, ColumnCount(context, "DefaultRiskHint"), "Down must drop the column");
                Assert.AreEqual(
                    "Legacy",
                    context.Database.SqlQuery<string>($"SELECT Name AS Value FROM Project WHERE Id = {LegacyProjectId}").Single());
            }
        }

        private static void InsertLegacyProject(AQueenContext context)
        {
            var createdAt = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
            context.Database.ExecuteSql(
                $"INSERT INTO Project (Id, Name, WorkingDir, NormalizedWorkingDir, ChannelId, DefaultRunMode, CreatedAt, Archived) VALUES ({LegacyProjectId}, {"Legacy"}, {"C:/wd"}, {"c:/wd"}, NULL, {"APrime"}, {createdAt}, {false})");
        }

        private static ProjectDraft LegacyDraft(RiskClass hint) => new("Legacy", "C:/wd", "c:/wd", null, RunMode.APrime, hint);

        private static int ColumnCount(AQueenContext context, string column)
            => context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info('Project') WHERE name = {column}").Single();

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
