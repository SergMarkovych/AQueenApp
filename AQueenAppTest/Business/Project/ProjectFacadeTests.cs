using AQueen.App.Business.Project;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Tests.Business.Run;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Project
{
    // AB#821: project CRUD through the facade over the in-memory store and run index.
    // The SQLite store and the HTTP surface are covered by EfProjectStoreSqliteTests
    // and ProjectsEndpointTests.
    [TestClass]
    public class ProjectFacadeTests
    {
        private string _dirA;
        private string _dirB;
        private InMemoryProjectStore _store;
        private InMemoryRunIndex _index;
        private ProjectFacade _facade;

        [TestInitialize]
        public void Setup()
        {
            _dirA = Directory.CreateTempSubdirectory("aqueen-prj-a-").FullName;
            _dirB = Directory.CreateTempSubdirectory("aqueen-prj-b-").FullName;
            _store = new InMemoryProjectStore(TimeProvider.System);
            _index = new InMemoryRunIndex(TimeProvider.System);
            _facade = FacadeWith(StubWorkingDirPolicy.Unconfigured);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dirA, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_dirB, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task CreateProjectAsync_ValidRequest_ReturnsTrimmedProjectWithDefaults()
        {
            // Act
            var result = await _facade.CreateProjectAsync(Request("  Alpha  ", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            var project = result.Value;
            Assert.IsTrue(Ulid.TryParse(project.ProjectId, out _), "projectId must be a ULID");
            Assert.AreEqual("Alpha", project.Name);
            Assert.AreEqual(_dirA, project.WorkingDir);
            Assert.IsNull(project.ChannelId);
            Assert.AreEqual(RunMode.Governed, project.DefaultRunMode);
            Assert.IsFalse(project.Archived);
            Assert.AreEqual(0, project.ActiveTaskCount);
            Assert.IsNull(project.LastTaskAt);
        }

        [TestMethod]
        public async Task CreateProjectAsync_DirWithEarlierRuns_ReportsThemAsItsTasks()
        {
            // Arrange — a run started in the directory before the project existed.
            var earlier = _index.Register("g", _dirA);

            // Act
            var result = await _facade.CreateProjectAsync(Request("Alpha", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(1, result.Value.ActiveTaskCount);
            Assert.AreEqual(earlier.CreatedAt, result.Value.LastTaskAt);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        public async Task CreateProjectAsync_BlankName_FailsInvalid(string name)
        {
            // Act
            var result = await _facade.CreateProjectAsync(Request(name, _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
            Assert.AreEqual(0, _store.GetAll().Count, "a rejected project must not be stored");
        }

        [TestMethod]
        public async Task CreateProjectAsync_NameLongerThan100_FailsInvalid()
        {
            // Act
            var result = await _facade.CreateProjectAsync(Request(new string('n', 101), _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
        }

        [TestMethod]
        public async Task CreateProjectAsync_NameOf100AfterTrim_Succeeds()
        {
            // Act
            var result = await _facade.CreateProjectAsync(Request($" {new string('n', 100)} ", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(100, result.Value.Name.Length);
        }

        [TestMethod]
        public async Task CreateProjectAsync_ChannelIdLongerThan100_FailsInvalid()
        {
            // Arrange
            var request = Request("Alpha", _dirA);
            request.ChannelId = new string('c', 101);

            // Act
            var result = await _facade.CreateProjectAsync(request).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
        }

        [TestMethod]
        public async Task CreateProjectAsync_UndefinedDefaultRunMode_FailsInvalid()
        {
            // Arrange
            var request = Request("Alpha", _dirA);
            request.DefaultRunMode = (RunMode)99;

            // Act
            var result = await _facade.CreateProjectAsync(request).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
        }

        [TestMethod]
        public async Task CreateProjectAsync_WorkingDirOutsideAllowedRoots_FailsWorkingDirNotAllowed()
        {
            // Arrange
            var facade = FacadeWith(new StubWorkingDirPolicy(WorkingDirVerdict.OutsideRoots));

            // Act
            var result = await facade.CreateProjectAsync(Request("Alpha", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirNotAllowed, result.Error.Code);
            StringAssert.Contains(result.Error.Message, "workingDir is outside the allowed roots");
            Assert.AreEqual(0, _store.GetAll().Count);
        }

        [TestMethod]
        public async Task CreateProjectAsync_NonExistentWorkingDir_FailsWorkingDirNotFound()
        {
            // Arrange
            var missing = Path.Combine(_dirA, "does-not-exist");

            // Act
            var result = await _facade.CreateProjectAsync(Request("Alpha", missing)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirNotFound, result.Error.Code);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("  ")]
        public async Task CreateProjectAsync_BlankWorkingDir_FailsWorkingDirNotFound(string workingDir)
        {
            // Act
            var result = await _facade.CreateProjectAsync(Request("Alpha", workingDir)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirNotFound, result.Error.Code);
        }

        [TestMethod]
        public async Task CreateProjectAsync_DuplicateNameDifferentCase_FailsConflict()
        {
            // Arrange
            await CreateAsync("Alpha", _dirA).ConfigureAwait(false);

            // Act
            var result = await _facade.CreateProjectAsync(Request("ALPHA", _dirB)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
            Assert.AreEqual(1, _store.GetAll().Count);
        }

        [TestMethod]
        public async Task CreateProjectAsync_SameDirWithTrailingSeparatorAndOtherCasing_FailsConflict()
        {
            // Arrange — casing is only the same directory where paths compare case-insensitively.
            await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var sameDir = (OperatingSystem.IsWindows() ? _dirA.ToUpperInvariant() : _dirA) + Path.DirectorySeparatorChar;

            // Act
            var result = await _facade.CreateProjectAsync(Request("Beta", sameDir)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
        }

        [TestMethod]
        public async Task CreateProjectAsync_NameAndDirOfAnArchivedProject_Succeeds()
        {
            // Arrange
            var archived = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            await _facade.ArchiveProjectAsync(archived.ProjectId).ConfigureAwait(false);

            // Act
            var result = await _facade.CreateProjectAsync(Request("alpha", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreNotEqual(archived.ProjectId, result.Value.ProjectId);
        }

        [TestMethod]
        public async Task GetProjectsAsync_OrdersByNameAndHidesArchivedUnlessAsked()
        {
            // Arrange
            var dirC = Directory.CreateTempSubdirectory("aqueen-prj-c-").FullName;
            try
            {
                await CreateAsync("charlie", dirC).ConfigureAwait(false);
                await CreateAsync("Bravo", _dirB).ConfigureAwait(false);
                var alpha = await CreateAsync("alpha", _dirA).ConfigureAwait(false);
                await _facade.ArchiveProjectAsync(alpha.ProjectId).ConfigureAwait(false);

                // Act
                var visible = await _facade.GetProjectsAsync(includeArchived: false).ConfigureAwait(false);
                var all = await _facade.GetProjectsAsync(includeArchived: true).ConfigureAwait(false);

                // Assert
                CollectionAssert.AreEqual(new[] { "Bravo", "charlie" }, visible.Value.Select(p => p.Name).ToArray());
                CollectionAssert.AreEqual(new[] { "alpha", "Bravo", "charlie" }, all.Value.Select(p => p.Name).ToArray());
                Assert.IsTrue(all.Value[0].Archived);
            }
            finally
            {
                try { Directory.Delete(dirC, recursive: true); } catch (IOException) { }
            }
        }

        [TestMethod]
        public async Task GetProjectsAsync_CountsActiveRunsAndLatestRunAcrossPersistedAndDirMatchedRuns()
        {
            // Arrange — one Pending run started for the project, one finished run that
            // only shares its directory, one Running run elsewhere.
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var persisted = _index.Register("g1", _dirA, projectId: alpha.ProjectId);
            var dirMatched = _index.Register("g2", _dirA + Path.DirectorySeparatorChar);
            _index.Fail(dirMatched.RunId, "boom");
            var elsewhere = _index.Register("g3", _dirB);
            _index.MarkRunning(elsewhere.RunId);

            // Act
            var result = await _facade.GetProjectsAsync(includeArchived: false).ConfigureAwait(false);

            // Assert
            var project = result.Value.Single();
            Assert.AreEqual(1, project.ActiveTaskCount, "only the Pending run is active");
            var latest = persisted.CreatedAt > dirMatched.CreatedAt ? persisted.CreatedAt : dirMatched.CreatedAt;
            Assert.AreEqual(latest, project.LastTaskAt);
        }

        [TestMethod]
        public async Task GetProjectAsync_UnknownId_FailsNotFound()
        {
            // Act
            var result = await _facade.GetProjectAsync("01HV0M5W2K7Z3PXY7ZB9C0NTR1").ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.NotFound, result.Error.Code);
        }

        [TestMethod]
        public async Task UpdateProjectAsync_ReplacesEveryField()
        {
            // Arrange
            var created = await _facade.CreateProjectAsync(new ProjectRequestDto
            {
                Name = "Alpha",
                WorkingDir = _dirA,
                ChannelId = "chan-a",
                DefaultRunMode = RunMode.APrime,
            }).ConfigureAwait(false);

            // Act — an omitted channelId / defaultRunMode clears / resets them.
            var result = await _facade.UpdateProjectAsync(created.Value.ProjectId, Request("Alpha 2", _dirB)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(created.Value.ProjectId, result.Value.ProjectId);
            Assert.AreEqual("Alpha 2", result.Value.Name);
            Assert.AreEqual(_dirB, result.Value.WorkingDir);
            Assert.IsNull(result.Value.ChannelId);
            Assert.AreEqual(RunMode.Governed, result.Value.DefaultRunMode);
            Assert.AreEqual(created.Value.CreatedAt, result.Value.CreatedAt);
        }

        [TestMethod]
        public async Task UpdateProjectAsync_KeepingItsOwnNameAndDir_Succeeds()
        {
            // Arrange
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);

            // Act
            var result = await _facade.UpdateProjectAsync(alpha.ProjectId, Request("alpha", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("alpha", result.Value.Name);
        }

        [TestMethod]
        public async Task UpdateProjectAsync_AnotherProjectsName_FailsConflict()
        {
            // Arrange
            await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var bravo = await CreateAsync("Bravo", _dirB).ConfigureAwait(false);

            // Act
            var result = await _facade.UpdateProjectAsync(bravo.ProjectId, Request("alpha", _dirB)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
        }

        [TestMethod]
        public async Task UpdateProjectAsync_UnknownId_FailsNotFound()
        {
            // Act
            var result = await _facade.UpdateProjectAsync("01HV0M5W2K7Z3PXY7ZB9C0NTR1", Request("Alpha", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.NotFound, result.Error.Code);
        }

        [TestMethod]
        public async Task ArchiveProjectAsync_NoActiveRuns_ArchivesButKeepsTheProject()
        {
            // Arrange
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var finished = _index.Register("g", _dirA, projectId: alpha.ProjectId);
            _index.Fail(finished.RunId, "boom");

            // Act
            var result = await _facade.ArchiveProjectAsync(alpha.ProjectId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            var readBack = await _facade.GetProjectAsync(alpha.ProjectId).ConfigureAwait(false);
            Assert.IsTrue(readBack.IsSuccess, "an archived project is still readable");
            Assert.IsTrue(readBack.Value.Archived);
        }

        [TestMethod]
        public async Task ArchiveProjectAsync_WithAPendingRun_FailsConflict()
        {
            // Arrange
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            _index.Register("g", _dirA, projectId: alpha.ProjectId);

            // Act
            var result = await _facade.ArchiveProjectAsync(alpha.ProjectId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
            Assert.IsFalse(_store.Get(alpha.ProjectId).Archived);
        }

        [TestMethod]
        public async Task ArchiveProjectAsync_WithARunningRunInItsDirectory_FailsConflict()
        {
            // Arrange — started without a projectId, attributed by directory.
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var run = _index.Register("g", _dirA);
            _index.MarkRunning(run.RunId);

            // Act
            var result = await _facade.ArchiveProjectAsync(alpha.ProjectId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
        }

        [TestMethod]
        public async Task ArchiveProjectAsync_UnknownId_FailsNotFound()
        {
            // Act
            var result = await _facade.ArchiveProjectAsync("01HV0M5W2K7Z3PXY7ZB9C0NTR1").ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.NotFound, result.Error.Code);
        }

        private ProjectFacade FacadeWith(IWorkingDirPolicy policy)
            => new(_store, _index, policy, NullLogger<ProjectFacade>.Instance);

        private async Task<ProjectMessage> CreateAsync(string name, string workingDir)
        {
            var result = await _facade.CreateProjectAsync(Request(name, workingDir)).ConfigureAwait(false);
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            return result.Value;
        }

        private static ProjectRequestDto Request(string name, string workingDir)
            => new() { Name = name, WorkingDir = workingDir };
    }
}
