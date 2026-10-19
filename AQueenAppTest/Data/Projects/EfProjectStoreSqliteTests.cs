using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.Tests.TestBase;
using AQueen.Types.Enums;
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
            Assert.AreEqual(ProjectWorkingDir.Normalize(Dir("alpha")), readBack.NormalizedWorkingDir);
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

        private static string Dir(string name) => Path.Combine(Path.GetTempPath(), "aqueen-store-tests", name);

        private static ProjectDraft Draft(string name, string workingDir, string channelId = null, RunMode mode = RunMode.Governed)
            => new(name, workingDir, ProjectWorkingDir.Normalize(workingDir), channelId, mode);
    }
}
