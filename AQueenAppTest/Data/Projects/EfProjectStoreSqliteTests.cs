using AQueen.App.Data;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.Tests.Business.Run;
using AQueen.Tests.TestBase;
using AQueen.Types.Enums;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Projects
{
    // AB#821: EfProjectStore against real SQLite — the enum->string DefaultRunMode
    // column, the transaction around the uniqueness check, and Run.ProjectId.
    [TestClass]
    public class EfProjectStoreSqliteTests : SqliteIntegrationTestBase
    {
        private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

        [TestMethod]
        public void Create_ThenGet_RoundTripsEveryField()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));

            // Act
            var created = store.Create(Draft("Alpha", Dir("alpha"), channelId: "chan-a", mode: RunMode.APrime));
            var readBack = store.Get(created.Project.ProjectId);

            // Assert
            Assert.AreEqual(ProjectWriteStatus.Saved, created.Status);
            Assert.IsNotNull(readBack);
            Assert.AreEqual("Alpha", readBack.Name);
            Assert.AreEqual(Dir("alpha"), readBack.WorkingDir);
            Assert.AreEqual(StubWorkingDirPolicy.Unconfigured.ResolveRealPath(Dir("alpha")), readBack.NormalizedWorkingDir);
            Assert.AreEqual("chan-a", readBack.ChannelId);
            Assert.AreEqual(RunMode.APrime, readBack.DefaultRunMode);
            Assert.AreEqual(Start, readBack.CreatedAt);
            Assert.IsFalse(readBack.Archived);
        }

        [TestMethod]
        public void Create_NameOfANonArchivedProjectInOtherCase_IsNameTaken()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));
            store.Create(Draft("Alpha", Dir("alpha")));

            // Act
            var duplicate = store.Create(Draft("aLPHA", Dir("other")));

            // Assert
            Assert.AreEqual(ProjectWriteStatus.NameTaken, duplicate.Status);
            Assert.IsNull(duplicate.Project);
            Assert.AreEqual(1, store.GetAll().Count);
        }

        [TestMethod]
        public void Create_WorkingDirOfANonArchivedProject_IsWorkingDirTaken()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));
            store.Create(Draft("Alpha", Dir("alpha")));

            // Act
            var duplicate = store.Create(Draft("Bravo", Dir("alpha") + Path.DirectorySeparatorChar));

            // Assert
            Assert.AreEqual(ProjectWriteStatus.WorkingDirTaken, duplicate.Status);
        }

        [TestMethod]
        public void Create_NameAndDirOfAnArchivedProject_IsSaved()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));
            var original = store.Create(Draft("Alpha", Dir("alpha")));
            Assert.IsTrue(store.Archive(original.Project.ProjectId));

            // Act
            var replacement = store.Create(Draft("Alpha", Dir("alpha")));

            // Assert
            Assert.AreEqual(ProjectWriteStatus.Saved, replacement.Status);
            Assert.AreEqual(2, store.GetAll().Count, "archiving never deletes");
        }

        [TestMethod]
        public void Update_UnknownId_IsNotFound()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));

            // Act
            var result = store.Update("01HV0M5W2K7Z3PXY7ZB9C0NTR1", Draft("Alpha", Dir("alpha")));

            // Assert
            Assert.AreEqual(ProjectWriteStatus.NotFound, result.Status);
        }

        [TestMethod]
        public void Update_ToAnotherProjectsName_IsNameTakenAndChangesNothing()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));
            store.Create(Draft("Alpha", Dir("alpha")));
            var bravo = store.Create(Draft("Bravo", Dir("bravo"))).Project;

            // Act
            var result = store.Update(bravo.ProjectId, Draft("ALPHA", Dir("bravo")));

            // Assert
            Assert.AreEqual(ProjectWriteStatus.NameTaken, result.Status);
            Assert.AreEqual("Bravo", store.Get(bravo.ProjectId).Name);
        }

        [TestMethod]
        public void Update_ReplacesFieldsAndKeepsIdentity()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));
            var alpha = store.Create(Draft("Alpha", Dir("alpha"), channelId: "chan-a")).Project;

            // Act
            var result = store.Update(alpha.ProjectId, Draft("Alpha 2", Dir("alpha2"), mode: RunMode.APrime));

            // Assert
            Assert.AreEqual(ProjectWriteStatus.Saved, result.Status);
            var readBack = store.Get(alpha.ProjectId);
            Assert.AreEqual("Alpha 2", readBack.Name);
            Assert.AreEqual(Dir("alpha2"), readBack.WorkingDir);
            Assert.IsNull(readBack.ChannelId);
            Assert.AreEqual(RunMode.APrime, readBack.DefaultRunMode);
            Assert.AreEqual(alpha.CreatedAt, readBack.CreatedAt);
        }

        [TestMethod]
        public void Update_ArchivedProject_IsNotCheckedForUniqueness()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));
            var old = store.Create(Draft("Alpha", Dir("alpha"))).Project;
            store.Archive(old.ProjectId);
            store.Create(Draft("Alpha", Dir("alpha")));

            // Act
            var result = store.Update(old.ProjectId, Draft("Alpha", Dir("alpha")));

            // Assert
            Assert.AreEqual(ProjectWriteStatus.Saved, result.Status);
            Assert.IsTrue(store.Get(old.ProjectId).Archived, "an update does not unarchive");
        }

        [TestMethod]
        public void Archive_WithPinRunIds_PinsOnlyRunsThatHaveNoProject()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));
            var index = new EfRunIndex(Factory, SteppingClockFrom(Start));
            var alpha = store.Create(Draft("Alpha", Dir("alpha"))).Project;
            var loose = index.Register("loose", Dir("alpha")).RunId;
            var otherProjects = index.Register("other", Dir("alpha"), projectId: "01HV0M5W2K7Z3PXY7ZB9C0NTR1").RunId;
            var unlisted = index.Register("unlisted", Dir("alpha")).RunId;

            // Act
            var archived = store.Archive(alpha.ProjectId, [loose, otherProjects]);

            // Assert
            Assert.IsTrue(archived);
            Assert.IsTrue(store.Get(alpha.ProjectId).Archived);
            Assert.AreEqual(alpha.ProjectId, index.Get(loose).ProjectId);
            Assert.AreEqual("01HV0M5W2K7Z3PXY7ZB9C0NTR1", index.Get(otherProjects).ProjectId, "a run with a project keeps it");
            Assert.IsNull(index.Get(unlisted).ProjectId, "only the listed runs are pinned");
        }

        [TestMethod]
        public void Archive_UnknownId_ReturnsFalse()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));

            // Act
            var archived = store.Archive("01HV0M5W2K7Z3PXY7ZB9C0NTR1");

            // Assert
            Assert.IsFalse(archived);
        }

        [TestMethod]
        public async Task Create_EightConcurrentSameName_SavesExactlyOne()
        {
            // Arrange — a file database and a connection per context, as in production,
            // so the concurrent creates really race.
            var dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-prj-race-{Guid.NewGuid():N}.db");
            var options = new DbContextOptionsBuilder<AQueenContext>().UseSqlite($"Data Source={dbPath}").Options;
            try
            {
                using (var context = new AQueenContext(options))
                {
                    context.Database.EnsureCreated();
                }

                var store = new EfProjectStore(new FileContextFactory(options), TimeProvider.System);
                using var start = new ManualResetEventSlim();
                var creates = Enumerable.Range(0, 8)
                    .Select(i => Task.Run(() =>
                    {
                        start.Wait();
                        return store.Create(Draft("Same", Dir($"race-{i}"))).Status;
                    }))
                    .ToList();

                // Act
                start.Set();
                var statuses = await Task.WhenAll(creates);

                // Assert
                Assert.AreEqual(1, statuses.Count(s => s == ProjectWriteStatus.Saved), "exactly one create may win the name");
                Assert.AreEqual(7, statuses.Count(s => s == ProjectWriteStatus.NameTaken));
                Assert.AreEqual(1, store.GetAll().Count);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { File.Delete(dbPath); } catch (IOException) { }
            }
        }

        [TestMethod]
        public void RunIndexRegister_WithProjectId_RoundTripsOverRealSqlite()
        {
            // Arrange
            var index = new EfRunIndex(Factory, SteppingClockFrom(Start));

            // Act
            var withProject = index.Register("goal", "wd", projectId: "01HV0M5W2K7Z3PXY7ZB9C0NTR1");
            var withoutProject = index.Register("goal", "wd");

            // Assert
            Assert.AreEqual("01HV0M5W2K7Z3PXY7ZB9C0NTR1", index.Get(withProject.RunId).ProjectId);
            Assert.IsNull(index.Get(withoutProject.RunId).ProjectId);
        }

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }

        [TestMethod]
        public void DefaultRiskHint_RoundTrips_AndUpdateReplacesIt()
        {
            // Arrange
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));

            // Act
            var created = store.Create(Draft("Alpha", Dir("alpha"), hint: RiskClass.Low)).Project;
            var readBack = store.Get(created.ProjectId).DefaultRiskHint;
            store.Update(created.ProjectId, Draft("Alpha", Dir("alpha")));

            // Assert
            Assert.AreEqual(RiskClass.Low, readBack);
            Assert.IsNull(store.Get(created.ProjectId).DefaultRiskHint, "an update without a hint clears it");
        }

        [TestMethod]
        public void List_WithoutArchived_ReturnsNewestNonArchivedUpToTheLimit()
        {
            // Arrange — ids carry the creation order; the newest project is archived.
            Seed(("Alpha", 1, false), ("Bravo", 2, false), ("Charlie", 3, false), ("Delta", 4, true));
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));

            // Act
            var listed = store.List(includeArchived: false, limit: 2);

            // Assert
            CollectionAssert.AreEqual(new[] { "Charlie", "Bravo" }, listed.Select(p => p.Name).ToArray());
        }

        [TestMethod]
        public void List_IncludeArchived_PutsNonArchivedFirstThenNewestArchived()
        {
            // Arrange
            Seed(("Alpha", 1, false), ("Bravo", 2, true), ("Charlie", 3, true), ("Delta", 4, false));
            var store = new EfProjectStore(Factory, SteppingClockFrom(Start));

            // Act
            var listed = store.List(includeArchived: true, limit: 3);

            // Assert
            CollectionAssert.AreEqual(new[] { "Delta", "Alpha", "Charlie" }, listed.Select(p => p.Name).ToArray());
        }

        // Rows written straight to the table, so each id's ULID timestamp (Start + minutes) is chosen.
        private void Seed(params (string Name, int Minutes, bool Archived)[] projects)
        {
            using var context = Factory.CreateDbContext();
            foreach (var (name, minutes, archived) in projects)
            {
                var createdAt = Start.AddMinutes(minutes);
                context.Projects.Add(new ProjectEntity
                {
                    Id = AQueen.Types.Ids.Ulid.New(createdAt).Value,
                    Name = name,
                    WorkingDir = Dir(name),
                    NormalizedWorkingDir = Dir(name),
                    DefaultRunMode = RunMode.Governed,
                    CreatedAt = createdAt,
                    Archived = archived,
                });
            }

            context.SaveChanges();
        }

        private static string Dir(string name) => Path.Combine(Path.GetTempPath(), "aqueen-store-tests", name);

        private static ProjectDraft Draft(string name, string workingDir, string channelId = null, RunMode mode = RunMode.Governed, RiskClass? hint = null)
            => new(name, workingDir, StubWorkingDirPolicy.Unconfigured.ResolveRealPath(workingDir), channelId, mode, hint);
    }
}
