using System.Diagnostics;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Project;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Tests.Business.Run;
using AQueen.Tests.TestBase;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
        private readonly List<string> _links = [];
        private InMemoryProjectStore _store;
        private InMemoryRunIndex _index;
        private ProjectFacade _facade;

        [TestInitialize]
        public void Setup()
        {
            _dirA = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-prj-a-").FullName);
            _dirB = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-prj-b-").FullName);
            _index = new InMemoryRunIndex(TimeProvider.System);
            _store = new InMemoryProjectStore(TimeProvider.System, _index);
            _facade = FacadeWith(StubWorkingDirPolicy.Unconfigured);
        }

        [TestCleanup]
        public void Cleanup()
        {
            // Remove links first: a recursive delete of a tree holding a junction throws.
            foreach (var link in _links)
            {
                try { Directory.Delete(link); } catch (IOException) { }
            }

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

        // ADR-0023: the owner's project-level risk hint; there is no per-run field.
        [TestMethod]
        public async Task CreateProjectAsync_DefaultRiskHint_IsStoredAndReturned()
        {
            // Arrange
            var request = Request("Alpha", _dirA);
            request.DefaultRiskHint = RiskClass.Low;

            // Act
            var result = await _facade.CreateProjectAsync(request).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(RiskClass.Low, result.Value.DefaultRiskHint);
            Assert.AreEqual(RiskClass.Low, _store.Get(result.Value.ProjectId).DefaultRiskHint);
        }

        [TestMethod]
        public async Task CreateProjectAsync_NoDefaultRiskHint_IsNull()
        {
            // Act
            var result = await _facade.CreateProjectAsync(Request("Alpha", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.IsNull(result.Value.DefaultRiskHint);
        }

        [TestMethod]
        public async Task UpdateProjectAsync_SetsThenClearsTheDefaultRiskHint()
        {
            // Arrange
            var created = await _facade.CreateProjectAsync(Request("Alpha", _dirA)).ConfigureAwait(false);
            var set = Request("Alpha", _dirA);
            set.DefaultRiskHint = RiskClass.High;

            // Act
            var afterSet = await _facade.UpdateProjectAsync(created.Value.ProjectId, set).ConfigureAwait(false);
            var afterClear = await _facade.UpdateProjectAsync(created.Value.ProjectId, Request("Alpha", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(afterSet.IsSuccess, afterSet.Error?.Message);
            Assert.AreEqual(RiskClass.High, afterSet.Value.DefaultRiskHint);
            Assert.IsTrue(afterClear.IsSuccess, afterClear.Error?.Message);
            Assert.IsNull(afterClear.Value.DefaultRiskHint, "PUT replaces the project: an omitted hint clears it");
            Assert.IsNull(_store.Get(created.Value.ProjectId).DefaultRiskHint);
        }

        [TestMethod]
        [DataRow(RiskClass.Blocked)]
        [DataRow((RiskClass)42)]
        public async Task CreateAndUpdate_InvalidDefaultRiskHint_FailInvalid(RiskClass hint)
        {
            // Arrange
            var created = await _facade.CreateProjectAsync(Request("Alpha", _dirA)).ConfigureAwait(false);
            var request = Request("Beta", _dirB);
            request.DefaultRiskHint = hint;

            // Act
            var create = await _facade.CreateProjectAsync(request).ConfigureAwait(false);
            var update = await _facade.UpdateProjectAsync(created.Value.ProjectId, request).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(ProjectErrorCodes.Invalid, create.Error?.Code);
            Assert.AreEqual(ProjectErrorCodes.Invalid, update.Error?.Code);
            Assert.IsNull(_store.Get(created.Value.ProjectId).DefaultRiskHint, "a rejected PUT writes nothing");
        }

        // ADR-0021 D3: the per-project pause TTL; absent is the 7-day default.
        [TestMethod]
        public async Task CreateThenUpdateProject_PauseTtlDays_IsStored_AndAnOmittedOneClearsIt()
        {
            // Arrange
            var request = Request("Alpha", _dirA);
            request.PauseTtlDays = 2;

            // Act
            var created = await _facade.CreateProjectAsync(request).ConfigureAwait(false);
            var cleared = await _facade.UpdateProjectAsync(created.Value.ProjectId, Request("Alpha", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(created.IsSuccess, created.Error?.Message);
            Assert.AreEqual(2, created.Value.PauseTtlDays);
            Assert.IsTrue(cleared.IsSuccess, cleared.Error?.Message);
            Assert.IsNull(cleared.Value.PauseTtlDays, "PUT replaces the project: an omitted TTL clears it");
            Assert.IsNull(_store.Get(created.Value.ProjectId).PauseTtlDays);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(-1)]
        [DataRow(366)]
        public async Task CreateProjectAsync_PauseTtlDaysOutOfRange_FailsInvalid(int days)
        {
            // Arrange
            var request = Request("Alpha", _dirA);
            request.PauseTtlDays = days;

            // Act
            var result = await _facade.CreateProjectAsync(request).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error?.Code);
            StringAssert.Contains(result.Error.Message, "pauseTtlDays");
            Assert.AreEqual(0, _store.GetAll().Count);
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

            // Assert — the owning project is named; the caller's path is not echoed.
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
            Assert.AreEqual("workingDir is already used by project \"Alpha\".", result.Error.Message);
        }

        [TestMethod]
        public async Task ArchiveProjectAsync_PinsItsFolderAttributedRuns_SoANewProjectForTheFolderStartsEmpty()
        {
            // Arrange — a project-less run attributed to Alpha only by its folder.
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var run = _index.Register("g", _dirA);
            _index.Fail(run.RunId, "boom", RunStopReason.Error);

            // Act
            var archived = await _facade.ArchiveProjectAsync(alpha.ProjectId).ConfigureAwait(false);
            var bravo = await CreateAsync("Bravo", _dirA).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(archived.IsSuccess, archived.Error?.Message);
            Assert.AreEqual(alpha.ProjectId, _index.Get(run.RunId).ProjectId, "archiving pins the run to Alpha");
            Assert.IsNull(bravo.LastTaskAt, "Bravo must not inherit Alpha's history");
            Assert.AreEqual(0, bravo.ActiveTaskCount);
            var alphaNow = await _facade.GetProjectAsync(alpha.ProjectId).ConfigureAwait(false);
            Assert.AreEqual(run.CreatedAt, alphaNow.Value.LastTaskAt);
        }

        [TestMethod]
        public async Task ArchiveProjectAsync_RunStartedForAnotherProject_IsNotPinned()
        {
            // Arrange — Bravo's run sits in Alpha's folder but belongs to Bravo.
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var bravo = await CreateAsync("Bravo", _dirB).ConfigureAwait(false);
            var run = _index.Register("g", _dirA, projectId: bravo.ProjectId);
            _index.Fail(run.RunId, "boom", RunStopReason.Error);

            // Act
            await _facade.ArchiveProjectAsync(alpha.ProjectId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(bravo.ProjectId, _index.Get(run.RunId).ProjectId);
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
            _index.Fail(dirMatched.RunId, "boom", RunStopReason.Error);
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
        [DataRow("//?/")]
        [DataRow("//./")]
        public async Task CreateProjectAsync_ForwardSlashDevicePrefixedSpellingOfAnotherProjectsDir_FailsConflict(string prefix)
        {
            // Arrange — //?/C:/x is \\?\C:\x once GetFullPath has normalized separators.
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("device paths exist only on Windows.");
            }

            await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var spelling = prefix + _dirA.Replace('\\', '/');

            // Act
            var result = await _facade.CreateProjectAsync(Request("Bravo", spelling)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess, $"{spelling} is Alpha's folder");
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
        }

        [TestMethod]
        public async Task UpdateProjectAsync_MovingTheFolderWhileATaskIsActive_FailsConflictAndChangesNothing()
        {
            // Arrange — a Pending run attributed to Alpha by its folder.
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var run = _index.Register("g", _dirA);

            // Act
            var result = await _facade.UpdateProjectAsync(alpha.ProjectId, Request("Alpha", _dirB)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
            Assert.AreEqual(_dirA, _store.Get(alpha.ProjectId).WorkingDir);
            Assert.IsNull(_index.Get(run.RunId).ProjectId, "a refused update pins nothing");
        }

        [TestMethod]
        public async Task UpdateProjectAsync_MovingTheFolderAfterTasksFinish_KeepsTheOldRunsAttributed()
        {
            // Arrange — a finished project-less run in Alpha's old folder.
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var run = _index.Register("g", _dirA);
            _index.Fail(run.RunId, "boom", RunStopReason.Error);

            // Act
            var result = await _facade.UpdateProjectAsync(alpha.ProjectId, Request("Alpha", _dirB)).ConfigureAwait(false);
            var alphaNow = await _facade.GetProjectAsync(alpha.ProjectId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(_dirB, alphaNow.Value.WorkingDir);
            Assert.AreEqual(alpha.ProjectId, _index.Get(run.RunId).ProjectId, "the old run is pinned to Alpha");
            Assert.AreEqual(run.CreatedAt, alphaNow.Value.LastTaskAt);
        }

        [TestMethod]
        public async Task UpdateProjectAsync_SameFolder_PinsNothing()
        {
            // Arrange
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var run = _index.Register("g", _dirA);

            // Act — renaming with an active task is fine; the folder is unchanged.
            var result = await _facade.UpdateProjectAsync(alpha.ProjectId, Request("Alpha 2", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.IsNull(_index.Get(run.RunId).ProjectId);
        }

        [TestMethod]
        public async Task StartRunAsync_ProjectFolderJunctionRepointed_FailsWorkingDirNotAllowed()
        {
            // Arrange — Alpha's folder is a link to _dirA; it is later re-pointed elsewhere.
            var link = Path.Combine(_dirB, "alpha-link");
            CreateDirectoryLinkOrInconclusive(link, _dirA);
            var alpha = await CreateAsync("Alpha", link).ConfigureAwait(false);
            var elsewhere = Directory.CreateDirectory(Path.Combine(_dirB, "elsewhere")).FullName;
            Directory.Delete(link);
            CreateDirectoryLinkOrInconclusive(link, elsewhere);
            var runsRoot = Path.Combine(_dirB, "runs");
            var runs = new RunFacade(
                _index, new RunQueue(), new RunStore(runsRoot), new RunCancellationRegistry(_index), new StubRunInputAwaiter(),
                StubWorkingDirPolicy.Unconfigured, _store, AQueen.Tests.TestBase.PhaseRecorders.For(new RunStore(runsRoot)), AQueen.Tests.TestBase.PauseServices.For(_index), NullLogger<RunFacade>.Instance);

            // Act
            var result = await runs.StartRunAsync(new RunRequestDto { Goal = "g", ProjectId = alpha.ProjectId }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirNotAllowed, result.Error.Code);
            StringAssert.Contains(result.Error.Message, "the project's folder now resolves somewhere else");
            Assert.AreEqual(0, _index.GetAll().Count);
        }

        [TestMethod]
        [DataRow("chan\u0007nel")]
        [DataRow("chan\u202Enel")]
        [DataRow("chan\u200Bnel")]
        public async Task CreateProjectAsync_ChannelIdWithControlOrFormatChars_FailsInvalid(string channelId)
        {
            // Arrange
            var request = Request("Alpha", _dirA);
            request.ChannelId = channelId;

            // Act
            var result = await _facade.CreateProjectAsync(request).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
            Assert.AreEqual("channelId must not contain control or invisible formatting characters.", result.Error.Message);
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
            _index.Fail(finished.RunId, "boom", RunStopReason.Error);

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

        // ADR-0021 D3: a Paused run is unfinished business: it blocks archiving and counts as active.
        [TestMethod]
        public async Task ArchiveProjectAsync_WithAPausedRun_FailsConflict_AndThePausedRunCountsAsActive()
        {
            // Arrange
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var run = _index.Register("g", _dirA, projectId: alpha.ProjectId);
            _index.MarkRunning(run.RunId);
            var now = DateTimeOffset.UtcNow;
            _index.MarkPaused(run.RunId, new RunPause(1, "q?", now, now.AddDays(7), "tree"));

            // Act
            var result = await _facade.ArchiveProjectAsync(alpha.ProjectId).ConfigureAwait(false);
            var listed = await _facade.GetProjectAsync(alpha.ProjectId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error?.Code);
            Assert.IsFalse(_store.Get(alpha.ProjectId).Archived);
            Assert.AreEqual(1, listed.Value.ActiveTaskCount);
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

        [TestMethod]
        public async Task CreateProjectAsync_JunctionToAnotherProjectsDir_FailsConflict()
        {
            // Arrange — a link and its target are one directory, as the allowed-roots
            // check already treats them.
            await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var link = Path.Combine(_dirB, "link-to-a");
            CreateDirectoryLinkOrInconclusive(link, _dirA);

            // Act
            var result = await _facade.CreateProjectAsync(Request("Bravo", link)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess, "a project at a junction to another project's dir must be refused");
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
        }

        [TestMethod]
        public async Task GetProjectAsync_RunStartedThroughAJunction_CountsForTheTargetsProject()
        {
            // Arrange — a project-less run whose working dir is a link to the project's dir.
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var link = Path.Combine(_dirB, "link-to-a");
            CreateDirectoryLinkOrInconclusive(link, _dirA);
            _index.Register("g", link);

            // Act
            var result = await _facade.GetProjectAsync(alpha.ProjectId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, result.Value.ActiveTaskCount);
        }

        [TestMethod]
        public async Task CreateProjectAsync_DevicePrefixedSpellingOfAnotherProjectsDir_FailsConflict()
        {
            // Arrange
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive(@"\\?\ device paths exist only on Windows.");
            }

            await CreateAsync("Alpha", _dirA).ConfigureAwait(false);

            // Act
            var result = await _facade.CreateProjectAsync(Request("Bravo", @"\\?\" + _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
        }

        [TestMethod]
        [DataRow(@"\\localhost\")]
        [DataRow(@"\\?\UNC\localhost\")]
        [DataRow("//localhost/")]
        public async Task CreateProjectAsync_NetworkPathToALocalDir_FailsInvalid(string sharePrefix)
        {
            // Arrange — the admin share of the drive _dirA is on: the same directory
            // under a name no path string can tie back to it.
            var networkPath = AdminSharePath(sharePrefix, _dirA);

            // Act
            var result = await _facade.CreateProjectAsync(Request("Alpha", networkPath)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess, $"a network workingDir must be refused: {networkPath}");
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
            Assert.AreEqual("Network paths are not supported for projects; use a local folder.", result.Error.Message);
            Assert.AreEqual(0, _store.GetAll().Count);
        }

        [TestMethod]
        public async Task UpdateProjectAsync_ToANetworkPath_FailsInvalidAndKeepsTheLocalDir()
        {
            // Arrange
            var alpha = await CreateAsync("Alpha", _dirA).ConfigureAwait(false);
            var networkPath = AdminSharePath(@"\\localhost\", _dirA);

            // Act
            var result = await _facade.UpdateProjectAsync(alpha.ProjectId, Request("Alpha", networkPath)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
            Assert.AreEqual(_dirA, _store.Get(alpha.ProjectId).WorkingDir);
        }

        [TestMethod]
        [DataRow(".")]
        [DataRow("relative")]
        [DataRow("sub/dir")]
        public async Task CreateProjectAsync_RelativeWorkingDir_FailsInvalid(string workingDir)
        {
            // Arrange — a relative dir names a different directory after a restart from
            // another current directory. It exists here, so only its shape is refused.
            var existing = Path.Combine(Environment.CurrentDirectory, workingDir);
            var topLevel = Path.Combine(Environment.CurrentDirectory, workingDir.Split('/')[0]);
            var created = !Directory.Exists(topLevel);
            Directory.CreateDirectory(existing);

            try
            {
                // Act
                var result = await _facade.CreateProjectAsync(Request("Alpha", workingDir)).ConfigureAwait(false);

                // Assert
                Assert.IsFalse(result.IsSuccess, "a relative workingDir must be refused");
                Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
                Assert.AreEqual(0, _store.GetAll().Count);
            }
            finally
            {
                if (created)
                {
                    try { Directory.Delete(topLevel, recursive: true); } catch (IOException) { }
                }
            }
        }

        [TestMethod]
        public async Task CreateProjectAsync_AbsoluteDirSpelledLoosely_StoresTheNormalizedAbsolutePath()
        {
            // Arrange
            var loose = Path.Combine(_dirA, "sub", "..") + Path.DirectorySeparatorChar;

            // Act
            var result = await _facade.CreateProjectAsync(Request("Alpha", loose)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(_dirA, result.Value.WorkingDir);
            Assert.AreEqual(_dirA, _store.Get(result.Value.ProjectId).WorkingDir);
        }

        [TestMethod]
        [DataRow("bell\u0007name")]
        [DataRow("right\u202Eto-left")]
        [DataRow("zero\u200Bwidth")]
        public async Task CreateProjectAsync_NameWithControlOrFormatChars_FailsInvalid(string name)
        {
            // Act
            var result = await _facade.CreateProjectAsync(Request(name, _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
        }

        [TestMethod]
        public async Task CreateProjectAsync_NameWithALoneSurrogate_FailsInvalid()
        {
            // Arrange — built in code: a lone surrogate cannot survive a [DataRow] (attribute
            // strings are stored as UTF-8 and come back as U+FFFD).
            var name = "lone" + (char)0xD800 + "surrogate";

            // Act
            var result = await _facade.CreateProjectAsync(Request(name, _dirA)).ConfigureAwait(false);

            // Assert — reported as a bad character, not as a missing name.
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
            Assert.AreEqual("name must not contain control, invisible formatting or invalid characters.", result.Error.Message);
        }

        [TestMethod]
        public async Task CreateProjectAsync_DecomposedSpellingOfAnExistingName_FailsConflict()
        {
            // Arrange — "Café" with a precomposed é, then with e + combining acute.
            await CreateAsync("Caf\u00E9", _dirA).ConfigureAwait(false);

            // Act
            var result = await _facade.CreateProjectAsync(Request("Cafe\u0301", _dirB)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Conflict, result.Error.Code);
        }

        [TestMethod]
        public async Task CreateProjectAsync_DecomposedName_IsStoredNfc()
        {
            // Act
            var result = await _facade.CreateProjectAsync(Request("Cafe\u0301", _dirA)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("Caf\u00E9", result.Value.Name);
        }

        // C:\x as <prefix>c$\x. Inconclusive off Windows, where UNC paths do not exist.
        private static string AdminSharePath(string sharePrefix, string localDir)
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("UNC paths exist only on Windows.");
            }

            return $"{sharePrefix}{char.ToLowerInvariant(localDir[0])}${localDir[2..]}";
        }

        // Symbolic links need Developer Mode/admin on Windows; a directory junction does
        // not, so fall back to `mklink /J` (as WorkingDirPolicyTests does). Inconclusive
        // (never a silent pass) when neither can be created here.
        private void CreateDirectoryLinkOrInconclusive(string link, string target)
        {
            _links.Add(link);
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Inconclusive($"symlink could not be created here: {ex.GetType().Name}");
                }

                var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = Process.Start(psi);
                process.WaitForExit();
            }

            if (new DirectoryInfo(link).LinkTarget is null)
            {
                Assert.Inconclusive("neither a symlink nor a junction could be created here.");
            }
        }

        private ProjectFacade FacadeWith(IWorkingDirPolicy policy)
            => new(_store, _index, policy, new UncommittedChangesProbe(NullLogger<UncommittedChangesProbe>.Instance), new ProjectLifecycleGate(), Options.Create(new ProjectsOptions()), NullLogger<ProjectFacade>.Instance);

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
