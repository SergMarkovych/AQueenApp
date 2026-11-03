using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Project;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // AB#821: the run facade's project behaviour — starting a run by projectId, the
    // project / phase fields on RunMessage, and the GET /api/runs filters.
    [TestClass]
    public class RunFacadeProjectTests
    {
        private string _dirA;
        private string _dirB;
        private string _runsRoot;
        private InMemoryRunIndex _index;
        private InMemoryProjectStore _store;
        private RunStore _runStore;
        private RunFacade _facade;

        [TestInitialize]
        public void Setup()
        {
            _dirA = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-runprj-a-").FullName);
            _dirB = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-runprj-b-").FullName);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runprj-runs-{Guid.NewGuid():N}");
            _index = new InMemoryRunIndex(TimeProvider.System);
            _store = new InMemoryProjectStore(TimeProvider.System, _index);
            _runStore = new RunStore(_runsRoot);
            _facade = FacadeWith(StubWorkingDirPolicy.Unconfigured);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dirA, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_dirB, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task StartRunAsync_ForProject_TakesDirChannelAndModeFromTheProject()
        {
            // Arrange
            var project = AddProject("Alpha", _dirA, channelId: "chan-a", mode: RunMode.APrime);

            // Act
            var result = await _facade.StartRunAsync(new RunRequestDto { Goal = "g", ProjectId = project.ProjectId }).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            var record = _index.Get(result.Value.RunId);
            Assert.AreEqual(_dirA, record.WorkingDir);
            Assert.AreEqual("chan-a", record.ChannelId);
            Assert.AreEqual(RunMode.APrime, record.Mode);
            Assert.AreEqual(project.ProjectId, record.ProjectId);
            Assert.AreEqual("chan-a", await _facade.GetChannelIdAsync(record.RunId).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task StartRunAsync_ForProject_RequestChannelAndModeOverrideTheDefaults()
        {
            // Arrange
            var project = AddProject("Alpha", _dirA, channelId: "chan-a", mode: RunMode.APrime);

            // Act
            var result = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "g",
                ProjectId = project.ProjectId,
                ChannelId = "chan-request",
                RunMode = RunMode.Governed,
            }).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            var record = _index.Get(result.Value.RunId);
            Assert.AreEqual("chan-request", record.ChannelId);
            Assert.AreEqual(RunMode.Governed, record.Mode);
        }

        [TestMethod]
        public async Task StartRunAsync_ForProject_SameDirSpelledDifferently_IsAccepted()
        {
            // Arrange
            var project = AddProject("Alpha", _dirA);
            var sameDir = (OperatingSystem.IsWindows() ? _dirA.ToUpperInvariant() : _dirA) + Path.DirectorySeparatorChar;

            // Act
            var result = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "g",
                ProjectId = project.ProjectId,
                WorkingDir = sameDir,
            }).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(_dirA, _index.Get(result.Value.RunId).WorkingDir, "the project's directory is used");
        }

        [TestMethod]
        public async Task StartRunAsync_ForProject_ConflictingWorkingDir_FailsInvalidAndRegistersNothing()
        {
            // Arrange
            var project = AddProject("Alpha", _dirA);

            // Act
            var result = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "g",
                ProjectId = project.ProjectId,
                WorkingDir = _dirB,
            }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.Invalid, result.Error.Code);
            StringAssert.Contains(result.Error.Message, "workingDir conflicts with the project");
            Assert.AreEqual(0, _index.GetAll().Count);
        }

        [TestMethod]
        public async Task StartRunAsync_ArchivedProject_FailsProjectNotFound()
        {
            // Arrange
            var project = AddProject("Alpha", _dirA);
            _store.Archive(project.ProjectId);

            // Act
            var result = await _facade.StartRunAsync(new RunRequestDto { Goal = "g", ProjectId = project.ProjectId }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.NotFound, result.Error.Code);
            Assert.AreEqual(0, _index.GetAll().Count);
        }

        [TestMethod]
        public async Task StartRunAsync_UnknownProject_FailsProjectNotFound()
        {
            // Act
            var result = await _facade.StartRunAsync(new RunRequestDto { Goal = "g", ProjectId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1" })
                .ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ProjectErrorCodes.NotFound, result.Error.Code);
        }

        [TestMethod]
        public async Task StartRunAsync_ProjectDirNowOutsideAllowedRoots_FailsWorkingDirNotAllowed()
        {
            // Arrange — the project was valid when created; the policy now refuses its dir.
            var project = AddProject("Alpha", _dirA);
            var facade = FacadeWith(new StubWorkingDirPolicy(WorkingDirVerdict.OutsideRoots));

            // Act
            var result = await facade.StartRunAsync(new RunRequestDto { Goal = "g", ProjectId = project.ProjectId }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirNotAllowed, result.Error.Code);
            Assert.AreEqual(0, _index.GetAll().Count);
        }

        [TestMethod]
        public async Task StartRunAsync_ForProject_BlankGoal_FailsRequired()
        {
            // Arrange
            var project = AddProject("Alpha", _dirA);

            // Act
            var result = await _facade.StartRunAsync(new RunRequestDto { Goal = " ", ProjectId = project.ProjectId }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("ERRRUN001", result.Error.Code);
        }

        [TestMethod]
        public async Task StartRunAsync_WithoutProjectOrWorkingDir_FailsRequired()
        {
            // Act
            var result = await _facade.StartRunAsync(new RunRequestDto { Goal = "g" }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("ERRRUN001", result.Error.Code);
        }

        [TestMethod]
        public async Task GetRunAsync_RunStartedForAProject_ReportsItsIdAndName()
        {
            // Arrange
            var project = AddProject("Alpha", _dirA);
            var started = await _facade.StartRunAsync(new RunRequestDto { Goal = "g", ProjectId = project.ProjectId }).ConfigureAwait(false);

            // Act
            var result = await _facade.GetRunAsync(started.Value.RunId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(project.ProjectId, result.Value.ProjectId);
            Assert.AreEqual("Alpha", result.Value.ProjectName);
        }

        [TestMethod]
        public async Task GetRunAsync_RunWithoutProjectInAProjectsDir_ReportsThatProject()
        {
            // Arrange
            var project = AddProject("Alpha", _dirA);
            var run = _index.Register("g", _dirA + Path.DirectorySeparatorChar);

            // Act
            var result = await _facade.GetRunAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(project.ProjectId, result.Value.ProjectId);
            Assert.AreEqual("Alpha", result.Value.ProjectName);
        }

        [TestMethod]
        public async Task GetRunAsync_PersistedProjectWinsOverAnotherProjectsDir()
        {
            // Arrange
            var alpha = AddProject("Alpha", _dirA);
            AddProject("Bravo", _dirB);
            var run = _index.Register("g", _dirB, projectId: alpha.ProjectId);

            // Act
            var result = await _facade.GetRunAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(alpha.ProjectId, result.Value.ProjectId);
            Assert.AreEqual("Alpha", result.Value.ProjectName);
        }

        [TestMethod]
        public async Task GetRunAsync_DirOfAnArchivedAndAnActiveProject_ReportsTheActiveOne()
        {
            // Arrange
            var archived = AddProject("Old", _dirA);
            _store.Archive(archived.ProjectId);
            var current = AddProject("New", _dirA);
            var run = _index.Register("g", _dirA);

            // Act
            var result = await _facade.GetRunAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(current.ProjectId, result.Value.ProjectId);
        }

        [TestMethod]
        public async Task GetRunAsync_AfterItsFolderProjectIsArchivedAndReplaced_StillReportsTheArchivedProject()
        {
            // Arrange — a project-less run in Alpha's folder; Alpha is archived and Bravo
            // created for the same folder.
            var projects = new ProjectFacade(_store, _index, StubWorkingDirPolicy.Unconfigured, new UncommittedChangesProbe(NullLogger<UncommittedChangesProbe>.Instance), new ProjectLifecycleGate(), Options.Create(new ProjectsOptions()), NullLogger<ProjectFacade>.Instance);
            var alpha = (await projects.CreateProjectAsync(new ProjectRequestDto { Name = "Alpha", WorkingDir = _dirA }).ConfigureAwait(false)).Value;
            var run = _index.Register("g", _dirA);
            _index.Fail(run.RunId, "boom", RunStopReason.Error);
            await projects.ArchiveProjectAsync(alpha.ProjectId).ConfigureAwait(false);
            var bravo = (await projects.CreateProjectAsync(new ProjectRequestDto { Name = "Bravo", WorkingDir = _dirA }).ConfigureAwait(false)).Value;

            // Act
            var result = await _facade.GetRunAsync(run.RunId).ConfigureAwait(false);
            var bravoNow = await projects.GetProjectAsync(bravo.ProjectId).ConfigureAwait(false);

            // Assert — run history keeps its project.
            Assert.AreEqual(alpha.ProjectId, result.Value.ProjectId);
            Assert.AreEqual("Alpha", result.Value.ProjectName);
            Assert.IsNull(bravoNow.Value.LastTaskAt);
        }

        [TestMethod]
        public async Task GetRunAsync_RunOutsideEveryProject_HasNoProject()
        {
            // Arrange
            AddProject("Alpha", _dirA);
            var run = _index.Register("g", _dirB);

            // Act
            var result = await _facade.GetRunAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.IsNull(result.Value.ProjectId);
            Assert.IsNull(result.Value.ProjectName);
        }

        [TestMethod]
        public async Task GetRunAsync_ActiveRunWithProgress_ReportsCurrentPhase()
        {
            // Arrange
            var run = _index.Register("g", _dirA);
            _index.MarkRunning(run.RunId);
            WriteProgress(run.RunId, RunPhase.Acting);

            // Act
            var result = await _facade.GetRunAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunPhase.Acting, result.Value.CurrentPhase);
        }

        [TestMethod]
        public async Task GetRunAsync_PendingRunBeforeAnyStage_HasNoCurrentPhase()
        {
            // Arrange
            var run = _index.Register("g", _dirA);

            // Act
            var result = await _facade.GetRunAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.IsNull(result.Value.CurrentPhase);
        }

        [TestMethod]
        public async Task GetRunAsync_TerminalRunWithProgress_HasNoCurrentPhase()
        {
            // Arrange
            var run = _index.Register("g", _dirA);
            WriteProgress(run.RunId, RunPhase.Failed);
            _index.Fail(run.RunId, "boom", RunStopReason.Error);

            // Act
            var result = await _facade.GetRunAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.IsNull(result.Value.CurrentPhase);
        }

        [TestMethod]
        public async Task GetRunsAsync_ProjectAndActiveFilters_SelectTheMatchingRuns()
        {
            // Arrange
            var alpha = AddProject("Alpha", _dirA);
            AddProject("Bravo", _dirB);
            var alphaPending = _index.Register("alpha pending", _dirB, projectId: alpha.ProjectId).RunId;
            var alphaDone = _index.Register("alpha done", _dirA).RunId;
            _index.Fail(alphaDone, "boom", RunStopReason.Error);
            var bravoPending = _index.Register("bravo pending", _dirB).RunId;
            var loosePending = _index.Register("no project", Path.GetTempPath()).RunId;

            // Act
            var forAlpha = await _facade.GetRunsAsync(alpha.ProjectId).ConfigureAwait(false);
            var activeForAlpha = await _facade.GetRunsAsync(alpha.ProjectId, activeOnly: true).ConfigureAwait(false);
            var active = await _facade.GetRunsAsync(activeOnly: true).ConfigureAwait(false);
            var unknown = await _facade.GetRunsAsync("01HV0M5W2K7Z3PXY7ZB9C0NTR1").ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEquivalent(new[] { alphaPending, alphaDone }, Ids(forAlpha));
            CollectionAssert.AreEquivalent(new[] { alphaPending }, Ids(activeForAlpha));
            CollectionAssert.AreEquivalent(new[] { alphaPending, bravoPending, loosePending }, Ids(active));
            Assert.IsTrue(unknown.IsSuccess);
            Assert.AreEqual(0, unknown.Value.Count, "an unknown projectId filters to nothing, not an error");
        }

        private RunFacade FacadeWith(IWorkingDirPolicy policy)
            => new(
                _index, new RunQueue(), _runStore, new RunCancellationRegistry(_index), new StubRunInputAwaiter(), policy,
                _store, AQueen.Tests.TestBase.PhaseRecorders.For(_runStore), AQueen.Tests.TestBase.PauseServices.For(_index, _runStore), NullLogger<RunFacade>.Instance);

        private ProjectRecord AddProject(string name, string workingDir, string channelId = null, RunMode mode = RunMode.Governed)
        {
            var write = _store.Create(new ProjectDraft(name, workingDir, StubWorkingDirPolicy.Unconfigured.ResolveRealPath(workingDir), channelId, mode));
            Assert.AreEqual(ProjectWriteStatus.Saved, write.Status);
            return write.Project;
        }

        private void WriteProgress(string runId, RunPhase phase)
        {
            var now = DateTimeOffset.UtcNow;
            _runStore.WriteProgress(new RunProgress(runId, phase, now, [new RunPhaseMark(phase, now)]));
        }

        private static string[] Ids(Result<IReadOnlyList<RunMessage>> result)
            => [.. result.Value.Select(r => r.RunId)];
    }
}
