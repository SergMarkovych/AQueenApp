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
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Project
{
    // AB#826: archiving a project and starting a run for it are serialized by the project's
    // lifecycle gate. Each race is placed deterministically: a store / index hook starts the
    // other operation inside the first one's held region, between its check and its write.
    [TestClass]
    public class ProjectLifecycleGateTests
    {
        private string _dir;
        private string _runsRoot;
        private InMemoryRunIndex _index;
        private InMemoryProjectStore _store;
        private HookedProjectStore _hookedStore;
        private HookedRunIndex _hookedIndex;
        private ProjectFacade _projects;
        private RunFacade _runs;

        [TestInitialize]
        public void Setup()
        {
            _dir = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-gate-").FullName);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-gate-runs-{Guid.NewGuid():N}");
            _index = new InMemoryRunIndex(TimeProvider.System);
            _store = new InMemoryProjectStore(TimeProvider.System, _index);
            _hookedStore = new HookedProjectStore(_store);
            _hookedIndex = new HookedRunIndex(_index);

            var gate = new ProjectLifecycleGate();
            var runStore = new RunStore(_runsRoot);
            _projects = new ProjectFacade(
                _hookedStore, _index, StubWorkingDirPolicy.Unconfigured, new UncommittedChangesProbe(NullLogger<UncommittedChangesProbe>.Instance),
                gate, Options.Create(new ProjectsOptions()), NullLogger<ProjectFacade>.Instance);
            _runs = new RunFacade(
                _hookedIndex, new RunQueue(), runStore, new RunCancellationRegistry(_index), new StubRunInputAwaiter(), StubWorkingDirPolicy.Unconfigured,
                _hookedStore, PhaseRecorders.For(runStore), PauseServices.For(_index, runStore), NullLogger<RunFacade>.Instance, lifecycleGate: gate);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task ArchiveProjectAsync_RunStartsBetweenItsCheckAndWrite_RunIsRefused()
        {
            // Arrange — the run start begins after the archive found no active run, before it writes.
            var project = AddProject("Alpha");
            Task<Result<RunAcceptedMessage>> start = null;
            _hookedStore.BeforeArchive = () => start = _runs.StartRunAsync(new RunRequestDto { Goal = "g", ProjectId = project.ProjectId });

            // Act
            var archive = await _projects.ArchiveProjectAsync(project.ProjectId).ConfigureAwait(false);
            Assert.IsNotNull(start, "the archive hook must have started the run");
            var run = await start.ConfigureAwait(false);

            // Assert — exactly one wins: the archive.
            Assert.IsTrue(archive.IsSuccess, archive.Error?.Message);
            Assert.IsFalse(run.IsSuccess, "a run must not register on a project archived while it was starting");
            Assert.AreEqual(ProjectErrorCodes.NotFound, run.Error.Code);
            StringAssert.Contains(run.Error.Message, "is archived");
            Assert.AreEqual(0, _index.GetAll().Count, "no run may be registered");
        }

        [TestMethod]
        public async Task UpdateProjectAsync_RunStartsBetweenFolderMoveCheckAndWrite_RunIsRefused()
        {
            // Arrange — the run start begins after the move found no active run, before it
            // writes the new folder.
            var project = AddProject("Alpha");
            var newDir = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-gate-moved-").FullName);
            Task<Result<RunAcceptedMessage>> start = null;
            _hookedStore.BeforeUpdate = () => start = _runs.StartRunAsync(new RunRequestDto { Goal = "g", ProjectId = project.ProjectId });

            try
            {
                // Act
                var update = await _projects.UpdateProjectAsync(project.ProjectId, new ProjectRequestDto { Name = "Alpha", WorkingDir = newDir }).ConfigureAwait(false);
                Assert.IsNotNull(start, "the update hook must have started the run");
                var run = await start.ConfigureAwait(false);

                // Assert — exactly one wins: the move.
                Assert.IsTrue(update.IsSuccess, update.Error?.Message);
                Assert.AreEqual(newDir, _store.Get(project.ProjectId).WorkingDir);
                Assert.IsFalse(run.IsSuccess, "a run must not register in the folder its project moved away from");
                Assert.AreEqual(ProjectErrorCodes.Conflict, run.Error.Code);
                Assert.AreEqual(0, _index.GetAll().Count, "no run may be registered");
            }
            finally
            {
                try { Directory.Delete(newDir, recursive: true); } catch (IOException) { }
            }
        }

        [TestMethod]
        public async Task UpdateProjectAsync_MovedAwayAfterItsFirstRead_DecidesOnTheCurrentFolder()
        {
            // Arrange — after update B reads the project in its first folder (before its gate),
            // update A moves it to a second folder and a run starts there. B then asks for the
            // first folder back: a move away from a folder with an active run.
            var project = AddProject("Alpha");
            var secondDir = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-gate-second-").FullName);
            Task<Result<ProjectMessage>> moveA = null;
            _hookedStore.AfterGet = () =>
            {
                moveA = _projects.UpdateProjectAsync(project.ProjectId, new ProjectRequestDto { Name = "Alpha", WorkingDir = secondDir });
                _index.Register("g", secondDir, projectId: project.ProjectId);
            };

            try
            {
                // Act
                var moveB = await _projects.UpdateProjectAsync(project.ProjectId, new ProjectRequestDto { Name = "Alpha", WorkingDir = _dir }).ConfigureAwait(false);
                Assert.IsNotNull(moveA, "the read hook must have started the first move");
                var movedA = await moveA.ConfigureAwait(false);

                // Assert — A moved the project; B is refused because the run in the second folder is active.
                Assert.IsTrue(movedA.IsSuccess, movedA.Error?.Message);
                Assert.IsFalse(moveB.IsSuccess, "a move must be judged on the folder the project is in now");
                Assert.AreEqual(ProjectErrorCodes.Conflict, moveB.Error.Code);
                StringAssert.Contains(moveB.Error.Message, "pending or running");
                Assert.AreEqual(secondDir, _store.Get(project.ProjectId).WorkingDir);
            }
            finally
            {
                try { Directory.Delete(secondDir, recursive: true); } catch (IOException) { }
            }
        }

        [TestMethod]
        public async Task StartRunAsync_ArchiveBetweenItsCheckAndRegistration_ArchiveIsRefused()
        {
            // Arrange — the archive begins after the run start found the project not archived,
            // before the run registers.
            var project = AddProject("Alpha");
            Task<Result> archive = null;
            _hookedIndex.BeforeRegister = () => archive = _projects.ArchiveProjectAsync(project.ProjectId);

            // Act
            var run = await _runs.StartRunAsync(new RunRequestDto { Goal = "g", ProjectId = project.ProjectId }).ConfigureAwait(false);
            Assert.IsNotNull(archive, "the register hook must have started the archive");
            var archived = await archive.ConfigureAwait(false);

            // Assert — exactly one wins: the run.
            Assert.IsTrue(run.IsSuccess, run.Error?.Message);
            Assert.IsFalse(archived.IsSuccess, "a project must not be archived while a run for it is registering");
            Assert.AreEqual(ProjectErrorCodes.Conflict, archived.Error.Code);
            Assert.IsFalse(_store.Get(project.ProjectId).Archived);
        }

        [TestMethod]
        public async Task AcquireAsync_SameProjectHeld_WaitsUntilReleased()
        {
            // Arrange
            var gate = new ProjectLifecycleGate();
            var first = await gate.AcquireAsync("p1", CancellationToken.None).ConfigureAwait(false);

            // Act
            var second = gate.AcquireAsync("p1", CancellationToken.None).AsTask();
            var waitedWhileHeld = !second.IsCompleted;
            await first.DisposeAsync().ConfigureAwait(false);
            var acquired = await second.ConfigureAwait(false);

            // Assert
            Assert.IsTrue(waitedWhileHeld, "a second hold of the same project must wait for the first");
            Assert.IsNotNull(acquired);
            await acquired.DisposeAsync().ConfigureAwait(false);
        }

        [TestMethod]
        public async Task AcquireAsync_OtherProjectHeld_DoesNotWait()
        {
            // Arrange
            var gate = new ProjectLifecycleGate();
            var held = await gate.AcquireAsync("p1", CancellationToken.None).ConfigureAwait(false);

            // Act
            var other = gate.AcquireAsync("p2", CancellationToken.None);

            // Assert
            Assert.IsTrue(other.IsCompletedSuccessfully, "projects must not share a gate");
            await (await other.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
            await held.DisposeAsync().ConfigureAwait(false);
        }

        [TestMethod]
        public async Task AcquireAsync_CancelledWhileWaiting_ThrowsAndLeavesTheGateFree()
        {
            // Arrange
            var gate = new ProjectLifecycleGate();
            var held = await gate.AcquireAsync("p1", CancellationToken.None).ConfigureAwait(false);
            using var cts = new CancellationTokenSource();
            var waiting = gate.AcquireAsync("p1", cts.Token);

            // Act
            await cts.CancelAsync().ConfigureAwait(false);
            var cancelled = false;
            try
            {
                await waiting.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            await held.DisposeAsync().ConfigureAwait(false);
            var next = gate.AcquireAsync("p1", CancellationToken.None);

            // Assert
            Assert.IsTrue(cancelled, "a cancelled wait must throw");
            Assert.IsTrue(next.IsCompletedSuccessfully, "a cancelled waiter must not keep the gate");
            await (await next.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
        }

        [TestMethod]
        public async Task DisposeAsync_Twice_ReleasesOnce()
        {
            // Arrange
            var gate = new ProjectLifecycleGate();
            var first = await gate.AcquireAsync("p1", CancellationToken.None).ConfigureAwait(false);
            await first.DisposeAsync().ConfigureAwait(false);
            var second = await gate.AcquireAsync("p1", CancellationToken.None).ConfigureAwait(false);

            // Act
            await first.DisposeAsync().ConfigureAwait(false);
            var third = gate.AcquireAsync("p1", CancellationToken.None);

            // Assert
            Assert.IsFalse(third.IsCompleted, "a repeated dispose must not release another holder's hold");
            await second.DisposeAsync().ConfigureAwait(false);
            await (await third.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
        }

        private ProjectRecord AddProject(string name)
        {
            var write = _store.Create(new ProjectDraft(name, _dir, StubWorkingDirPolicy.Unconfigured.ResolveRealPath(_dir), null, RunMode.Governed));
            Assert.AreEqual(ProjectWriteStatus.Saved, write.Status);
            return write.Project;
        }

        // Runs a hook once just before an archive / update reaches the real store, or just after a read.
        private sealed class HookedProjectStore(IProjectStore inner) : IProjectStore
        {
            public Action BeforeArchive { get; set; }

            public Action BeforeUpdate { get; set; }

            public Action AfterGet { get; set; }

            public ProjectRecord Get(string projectId)
            {
                var project = inner.Get(projectId);
                var hook = AfterGet;
                AfterGet = null;
                hook?.Invoke();
                return project;
            }

            public IReadOnlyList<ProjectRecord> GetAll() => inner.GetAll();

            public IReadOnlyList<ProjectRecord> List(bool includeArchived, int limit) => inner.List(includeArchived, limit);

            public ProjectWriteResult Create(ProjectDraft draft) => inner.Create(draft);

            public ProjectWriteResult Update(string projectId, ProjectDraft draft, IReadOnlyCollection<string> pinRunIds = null)
            {
                var hook = BeforeUpdate;
                BeforeUpdate = null;
                hook?.Invoke();
                return inner.Update(projectId, draft, pinRunIds);
            }

            public bool Archive(string projectId, IReadOnlyCollection<string> pinRunIds = null)
            {
                var hook = BeforeArchive;
                BeforeArchive = null;
                hook?.Invoke();
                return inner.Archive(projectId, pinRunIds);
            }
        }

        // Runs a hook once just before a run reaches the real index.
        private sealed class HookedRunIndex(IRunIndex inner) : IRunIndex
        {
            public Action BeforeRegister { get; set; }

            public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, RunMode mode = RunMode.Governed, string projectId = null, RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, TaskKind kind = TaskKind.FixBug)
            {
                var hook = BeforeRegister;
                BeforeRegister = null;
                hook?.Invoke();
                return inner.Register(goal, workingDir, channelId, domain, mode, projectId, source, inboxMessageId, idempotencyKey, followsRunId, kind);
            }

            public RunRecord FindByIdempotencyKey(string idempotencyKey) => inner.FindByIdempotencyKey(idempotencyKey);

            public RunRecord Get(string runId) => inner.Get(runId);

            public IReadOnlyList<RunRecord> GetAll() => inner.GetAll();

            public bool MarkRunning(string runId) => inner.MarkRunning(runId);

            public bool Complete(string runId, Outcome outcome) => inner.Complete(runId, outcome);

            public bool Fail(string runId, string error, RunStatus? expected = null) => inner.Fail(runId, error, expected);

            public bool MarkStopped(string runId, string reason, RunStatus? expected = null) => inner.MarkStopped(runId, reason, expected);

            public bool MarkPaused(string runId, RunPause pause) => inner.MarkPaused(runId, pause);

            public bool ResumePaused(string runId) => inner.ResumePaused(runId);

            public bool ReturnToPaused(string runId) => inner.ReturnToPaused(runId);

            public bool TryCountResume(string runId, int maxResumes) => inner.TryCountResume(runId, maxResumes);

            public bool RecordAcceptance(string runId, AQueen.Types.Acceptance.RunAcceptanceSummary summary, bool onlyIfUnrecorded = false)
                => inner.RecordAcceptance(runId, summary, onlyIfUnrecorded);

            public bool RecordShip(string runId, RunShip ship, ShipState? expected) => inner.RecordShip(runId, ship, expected);
        }
    }
}
