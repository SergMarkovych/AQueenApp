using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Tests.Business.Run;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#827 / AB#828 / AB#816: the stop lifecycle across RunFacade and the real
    // RunExecutionService drive. Every transition is a compare-and-swap on the run's
    // status, so a cancel and a dequeue racing each other — in either order — end in
    // exactly one final state, and a final state is never overwritten.
    [TestClass]
    public class RunStopLifecycleTests
    {
        private string _workingDir;
        private string _runsRoot;
        private InMemoryRunIndex _index;
        private RunCancellationRegistry _registry;
        private RecordingNotifier _notifier;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-wd-{Guid.NewGuid():N}");
            DotNetFolders.Seed(Directory.CreateDirectory(_workingDir).FullName);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
            _index = new InMemoryRunIndex(TimeProvider.System);
            _registry = new RunCancellationRegistry(_index);
            _notifier = new RecordingNotifier();
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task CancelWhileQueued_ThenDequeued_IsStoppedAtOnce_AndNeverDriven()
        {
            // Arrange
            var runId = await StartRunAsync().ConfigureAwait(false);
            var dispatcher = new ScriptedDispatcher(_ => Task.FromResult(SucceededOutcome()));
            var service = Executor(_index, dispatcher);

            // Act — the cancel lands first; the executor dequeues the run afterwards.
            var cancel = await Facade(_index).CancelAsync(runId).ConfigureAwait(false);
            var statusBeforeDequeue = _index.Get(runId).Status;
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Stopped, cancel.Value.Status);
            Assert.AreEqual(RunStatus.Stopped, statusBeforeDequeue, "the stop must not wait for a runner");
            Assert.AreEqual(0, dispatcher.Calls, "a run stopped while queued must never be dispatched");
            AssertStoppedByOwner(runId);
            Assert.AreEqual(1, _notifier.Completed.Count, "the owner is told once");
            Assert.AreEqual("Stopped", _notifier.Completed[0].Status);
        }

        [TestMethod]
        public async Task CancelLandingBetweenRegisterAndClaim_WinsTheClaim_AndTheRunIsNeverDriven()
        {
            // Arrange — the executor has registered its token; the cancel lands right
            // before its claim (the claim's compare-and-swap then finds the run Stopped).
            var runId = await StartRunAsync().ConfigureAwait(false);
            var dispatcher = new ScriptedDispatcher(_ => Task.FromResult(SucceededOutcome()));
            var executorIndex = new InterleavingIndex(_index);
            Task<Result<RunAcceptedMessage>> cancel = null;
            executorIndex.BeforeMarkRunning = () => cancel = Facade(_index).CancelAsync(runId);
            var service = Executor(executorIndex, dispatcher);

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var cancelled = await cancel.ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Stopped, cancelled.Value.Status);
            Assert.AreEqual(0, dispatcher.Calls, "the claim lost to the stop, so nothing is driven");
            AssertStoppedByOwner(runId);
            Assert.AreEqual(1, _notifier.Completed.Count, "the owner is told once");
            Assert.AreEqual("Stopped", _notifier.Completed[0].Status);
            Assert.IsFalse(_registry.IsRegistered(runId), "the skipped drive must not leave a registration behind");
        }

        [TestMethod]
        public async Task CancelLosingTheSwapToTheClaim_SignalsTheExecutor_AndLeavesTheFinalWriteToIt()
        {
            // Arrange — the executor registers and claims the run between the facade's
            // read (Pending) and its compare-and-swap.
            var runId = await StartRunAsync().ConfigureAwait(false);
            var facadeIndex = new InterleavingIndex(_index);
            var executorToken = CancellationToken.None;
            facadeIndex.BeforeMarkStopped = () =>
            {
                executorToken = _registry.Register(runId, CancellationToken.None);
                _index.MarkRunning(runId);
            };

            // Act
            var cancel = await Facade(facadeIndex).CancelAsync(runId).ConfigureAwait(false);

            // Assert — the response reports Running, the executor's token is cancelled,
            // and the facade did not write a final state over the executor's run.
            Assert.IsTrue(cancel.IsSuccess);
            Assert.AreEqual(RunStatus.Running, cancel.Value.Status);
            Assert.IsTrue(executorToken.IsCancellationRequested, "the executor that won the claim must be told to stop");
            Assert.AreEqual(RunStatus.Running, _index.Get(runId).Status, "only the executor records the final state");
        }

        [TestMethod]
        public async Task CancelWhileExecuting_EndsStopped_ByTheExecutor()
        {
            // Arrange — the run is cancelled from inside its own dispatch, then waits on
            // its token like a live model call would.
            var runId = await StartRunAsync().ConfigureAwait(false);
            Result<RunAcceptedMessage> cancel = null;
            var dispatcher = new ScriptedDispatcher(async ct =>
            {
                cancel = await Facade(_index).CancelAsync(runId).ConfigureAwait(false);
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return SucceededOutcome();
            });
            var service = Executor(_index, dispatcher);

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Running, cancel.Value.Status, "a live run is stopped through its executor");
            Assert.AreEqual(1, dispatcher.Calls);
            AssertStoppedByOwner(runId);
            Assert.AreEqual(1, _notifier.Completed.Count);
            Assert.AreEqual("Stopped", _notifier.Completed[0].Status);
        }

        [TestMethod]
        public async Task InterruptedRun_IsClaimedAndDrivenToItsOutcome()
        {
            // Arrange — stopped by a host shutdown, re-queued by the startup scan.
            var runId = await StartRunAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);
            _index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);
            var dispatcher = new ScriptedDispatcher(_ => Task.FromResult(SucceededOutcome()));
            var service = Executor(_index, dispatcher);

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, dispatcher.Calls, "an interrupted run stays resumable");
            Assert.AreEqual(RunStatus.Succeeded, _index.Get(runId).Status);
        }

        [TestMethod]
        public async Task UndrivenStop_ThenResumedExecutorClaims_BeforeTheSwap_EndsStoppedOnce()
        {
            // Arrange — a resumed run: Running in the index, no token yet. The facade sees
            // no registration; then the executor registers, claims and starts dispatching;
            // then the facade's Running -> Stopped swap lands and its Cancel hits that token.
            var runId = await StartRunAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);
            var dispatcher = new ScriptedDispatcher(WaitForCancellationAsync);
            var service = Executor(_index, dispatcher);
            var facadeIndex = new InterleavingIndex(_index);
            Task drive = null;
            facadeIndex.BeforeMarkStopped = () => drive = service.ExecuteRunAsync(runId, CancellationToken.None);

            // Act
            var cancel = await Facade(facadeIndex).CancelAsync(runId).ConfigureAwait(false);
            await drive.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Stopped, cancel.Value.Status);
            Assert.AreEqual(1, dispatcher.Calls, "the executor had started before the stop landed");
            AssertStoppedByOwner(runId);
            Assert.AreEqual(1, _notifier.Completed.Count, "the owner is told once");
            Assert.AreEqual("Stopped", _notifier.Completed[0].Status);
            Assert.IsFalse(_registry.IsRegistered(runId));
        }

        [TestMethod]
        public async Task DispatchThrowingAfterTheRunWasStoppedOutright_KeepsStopped_AndTellsTheOwnerStopped()
        {
            // Arrange — the run is stopped outright while dispatching, then dispatch throws.
            var runId = await StartRunAsync().ConfigureAwait(false);
            var dispatcher = new ScriptedDispatcher(_ =>
            {
                _index.MarkStopped(runId, RunInterruption.StoppedReason, RunStopReason.Owner, RunStatus.Running);
                throw new InvalidOperationException("boom");
            });
            var service = Executor(_index, dispatcher);

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertStoppedByOwner(runId);
            Assert.AreEqual(1, _notifier.Completed.Count);
            Assert.AreEqual("Stopped", _notifier.Completed[0].Status, "the owner hears the real final state, not Failed");
        }

        [TestMethod]
        public async Task InterruptedRun_EndingWithAStoppedOutcome_IsNotLeftLookingResumable()
        {
            // Arrange
            var runId = await StartRunAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);
            _index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);
            var dispatcher = new ScriptedDispatcher(_ => Task.FromResult(SucceededOutcome() with { Result = OutcomeResult.Stopped }));
            var service = Executor(_index, dispatcher);

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreNotEqual(RunInterruption.InterruptedReason, record.Error);
            Assert.IsFalse(RunInterruption.IsLive(record.Status, record.Error));
        }

        [TestMethod]
        public async Task InterruptedRunStoppedWhileWaitingToResume_IsNeverDriven_AndOwnerToldOnce()
        {
            // Arrange
            var runId = await StartRunAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);
            _index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);
            var dispatcher = new ScriptedDispatcher(_ => Task.FromResult(SucceededOutcome()));
            var service = Executor(_index, dispatcher);

            // Act — stopped, then the resumed drive dequeues it.
            var cancel = await Facade(_index).CancelAsync(runId).ConfigureAwait(false);
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Stopped, cancel.Value.Status);
            Assert.AreEqual(0, dispatcher.Calls);
            AssertStoppedByOwner(runId);
            Assert.AreEqual(1, _notifier.Completed.Count);
            Assert.AreEqual("Stopped", _notifier.Completed[0].Status);
        }

        [TestMethod]
        public async Task InterruptedRunStop_LosingTheSwapToTheResumedClaim_SignalsTheExecutor()
        {
            // Arrange — the resumed executor registers and claims between the facade's read
            // (Stopped/"Interrupted") and its compare-and-swap.
            var runId = await StartRunAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);
            _index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);
            var facadeIndex = new InterleavingIndex(_index);
            var executorToken = CancellationToken.None;
            facadeIndex.BeforeMarkStopped = () =>
            {
                executorToken = _registry.Register(runId, CancellationToken.None);
                _index.MarkRunning(runId);
            };

            // Act
            var cancel = await Facade(facadeIndex).CancelAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Running, cancel.Value.Status);
            Assert.IsTrue(executorToken.IsCancellationRequested, "the executor that won the claim must be told to stop");
            Assert.AreEqual(RunStatus.Running, _index.Get(runId).Status, "only the executor records the final state");
        }

        [TestMethod]
        public async Task StopLandingAfterComplete_DoesNotOverwriteSucceeded()
        {
            // Arrange — AB#816: the run completes, then a stop cancels its token while the
            // completion is still being reported, so the executor's cancel path runs.
            var runId = await StartRunAsync().ConfigureAwait(false);
            var dispatcher = new ScriptedDispatcher(_ => Task.FromResult(SucceededOutcome()));
            _notifier.OnNotify = ct =>
            {
                _registry.Cancel(runId);
                ct.ThrowIfCancellationRequested();
            };
            var service = Executor(_index, dispatcher);

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Succeeded, record.Status, "a stop after the run completed must not overwrite Succeeded");
            Assert.IsNotNull(record.Outcome);
        }

        [TestMethod]
        public async Task CancelOfSucceededRun_IsRefused_AndKeepsSucceeded()
        {
            // Arrange
            var runId = await StartRunAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);
            _index.Complete(runId, SucceededOutcome());

            // Act
            var cancel = await Facade(_index).CancelAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(cancel.IsSuccess);
            Assert.AreEqual(RunErrorCodes.Conflict, cancel.Error.Code);
            Assert.AreEqual(RunStatus.Succeeded, _index.Get(runId).Status);
        }

        private void AssertStoppedByOwner(string runId)
        {
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreEqual(RunInterruption.StoppedReason, record.Error, "an owner stop is not resumable");
            Assert.AreNotEqual(RunInterruption.InterruptedReason, record.Error);
        }

        private async Task<string> StartRunAsync()
        {
            var result = await Facade(_index)
                .StartRunAsync(new RunRequestDto { Goal = "g", WorkingDir = _workingDir })
                .ConfigureAwait(false);
            return result.Value.RunId;
        }

        private RunFacade Facade(IRunIndex index)
        {
            var runStore = new RunStore(_runsRoot);
            return new RunFacade(
                index, new RunQueue(), runStore, _registry, new StubRunInputAwaiter(), StubWorkingDirPolicy.Unconfigured,
                new InMemoryProjectStore(TimeProvider.System), PhaseRecorders.For(runStore), PauseServices.For(index, runStore), NullLogger<RunFacade>.Instance);
        }

        private RunExecutionService Executor(IRunIndex index, IRunModeDispatcher dispatcher)
        {
            var services = new ServiceCollection();
            services.AddScoped<IRunCompletionNotifier>(_ => _notifier);
            var provider = services.BuildServiceProvider();

            return new RunExecutionService(
                new RunQueue(),
                provider.GetRequiredService<IServiceScopeFactory>(),
                index,
                _registry,
                dispatcher,
                StubWorkingDirPolicy.Unconfigured,
                NullLogger<RunExecutionService>.Instance);
        }

        // Parks like a live model call until the run's token is cancelled; the cancel's
        // continuation runs on the pool, not inside the canceller's Cancel call.
        private static async Task<Outcome> WaitForCancellationAsync(CancellationToken ct)
        {
            var parked = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (ct.Register(() => parked.TrySetCanceled(ct)).ConfigureAwait(false))
            {
                return await parked.Task.ConfigureAwait(false);
            }
        }

        private static Outcome SucceededOutcome() => new(
            RunId: Ulid.New(),
            ContractId: Ulid.New(),
            TaskId: Ulid.New(),
            Result: OutcomeResult.Success,
            TotalSteps: 1,
            TotalDurationMs: 1,
            TotalUsage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
            SuccessCriteria: [],
            CriticVerdict: CriticVerdict.Pass,
            CriticNotes: "ok",
            FailureHandling: null);

        private sealed class ScriptedDispatcher(Func<CancellationToken, Task<Outcome>> run) : IRunModeDispatcher
        {
            public int Calls { get; private set; }

            public Task<Outcome> DispatchAsync(
                RunMode mode, Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
            {
                Calls++;
                return run(ct);
            }
        }

        private sealed class RecordingNotifier : IRunCompletionNotifier
        {
            public List<(string RunId, string Status)> Completed { get; } = [];

            public Action<CancellationToken> OnNotify { get; set; }

            public void Register(string aqueenRunId, string goal)
            {
            }

            public Task NotifyCompletedAsync(string aqueenRunId, string status, string verdict, CancellationToken ct)
            {
                var onNotify = OnNotify;
                OnNotify = null;
                onNotify?.Invoke(ct);
                Completed.Add((aqueenRunId, status));
                return Task.CompletedTask;
            }
        }

        // Runs a hook just before a transition reaches the real index, to place another
        // writer's move between a caller's read and its compare-and-swap. Each hook fires once.
        private sealed class InterleavingIndex(IRunIndex inner) : IRunIndex
        {
            public Action BeforeMarkRunning { get; set; }

            public Action BeforeMarkStopped { get; set; }

            public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, RunMode mode = RunMode.Governed, string projectId = null, AQueen.Types.Enums.RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, AQueen.Types.Enums.TaskKind kind = AQueen.Types.Enums.TaskKind.FixBug)
                => inner.Register(goal, workingDir, channelId, domain, mode, projectId, source, inboxMessageId, idempotencyKey, followsRunId, kind);

            public RunRecord FindByIdempotencyKey(string idempotencyKey) => inner.FindByIdempotencyKey(idempotencyKey);

            public RunRecord Get(string runId) => inner.Get(runId);

            public IReadOnlyList<RunRecord> GetAll() => inner.GetAll();

            public bool MarkRunning(string runId)
            {
                Fire(BeforeMarkRunning);
                BeforeMarkRunning = null;
                return inner.MarkRunning(runId);
            }

            public bool Complete(string runId, Outcome outcome) => inner.Complete(runId, outcome);

            public bool Fail(string runId, string error, RunStopReason stopReason, RunStatus? expected = null) => inner.Fail(runId, error, stopReason, expected);

            public bool MarkStopped(string runId, string reason, RunStopReason stopReason, RunStatus? expected = null)
            {
                Fire(BeforeMarkStopped);
                BeforeMarkStopped = null;
                return inner.MarkStopped(runId, reason, stopReason, expected);
            }

            public bool MarkPaused(string runId, RunPause pause) => inner.MarkPaused(runId, pause);

            public bool ResumePaused(string runId) => inner.ResumePaused(runId);

            public bool TryCountResume(string runId, int maxResumes) => inner.TryCountResume(runId, maxResumes);

            public bool RecordAcceptance(string runId, AQueen.Types.Acceptance.RunAcceptanceSummary summary, bool onlyIfUnrecorded = false) => inner.RecordAcceptance(runId, summary, onlyIfUnrecorded);

            public bool RecordShip(string runId, RunShip ship, AQueen.Messages.ShipState? expected) => inner.RecordShip(runId, ship, expected);

            private static void Fire(Action hook) => hook?.Invoke();
        }
    }
}
