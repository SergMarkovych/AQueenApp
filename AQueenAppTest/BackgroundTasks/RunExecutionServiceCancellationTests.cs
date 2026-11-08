using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.ModelGateway;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#502: when a run is cancelled (owner /control stop, or host shutdown) the
    // executor must clean up the run's Telegram topic + map and tell the owner
    // honestly — never report a normal completion — and must re-throw ONLY on host
    // shutdown so a /control stop keeps the drain loop alive. The cancellation
    // handling is exercised directly via the internal seam, so the full Queen graph
    // is not required to prove the leak fix.
    [TestClass]
    public class RunExecutionServiceCancellationTests
    {
        [TestMethod]
        public async Task ControlStop_CleansUpAndDoesNotRethrow()
        {
            // Retrieve
            var notifier = new RecordingNotifier();
            var index = new RecordingIndex();
            var service = Build(notifier, index);

            // Capture — only the per-run token cancelled; the host token is alive.
            var rethrow = await service.HandleRunCancellationAsync("run-1", CancellationToken.None)
                .ConfigureAwait(false);

            // Assert — owner told the run Stopped (not completed), topic-close/map-remove
            // path reached, run failed honestly, and the loop is NOT torn down.
            Assert.IsFalse(rethrow, "A /control stop must not re-throw — the drain loop continues.");
            Assert.AreEqual(1, notifier.Completed.Count, "Cleanup must notify the owner exactly once.");
            Assert.AreEqual("Stopped", notifier.Completed[0].Status, "A control-stop status must be honest: Stopped.");
            Assert.AreEqual("Stopped", index.StoppedWith, "The run must be marked Stopped (not Failed) on cancellation.");
        }

        // ADR-0021 D1: an interruption is not a completion — the run keeps its binding
        // and open topic for the resume, so the owner is not told it finished.
        [TestMethod]
        public async Task HostShutdown_RethrowsWithoutCompletionCleanup()
        {
            // Retrieve
            var notifier = new RecordingNotifier();
            var index = new RecordingIndex();
            var service = Build(notifier, index);
            using var host = new CancellationTokenSource();
            host.Cancel();

            // Capture — the host (stopping) token is cancelled: shutdown.
            var rethrow = await service.HandleRunCancellationAsync("run-1", host.Token).ConfigureAwait(false);

            // Assert — the run is recorded Interrupted (resumable), nobody is told it
            // finished, and the caller must re-throw to preserve shutdown semantics.
            Assert.IsTrue(rethrow, "Host shutdown must re-throw.");
            Assert.AreEqual("Interrupted", index.StoppedWith, "A host-shutdown stop must be recorded as Interrupted.");
            Assert.AreEqual(0, notifier.Completed.Count, "An interrupted run must not get a completion notice.");
        }

        [TestMethod]
        public async Task Cleanup_UsesFreshNonCancelledToken()
        {
            // Retrieve — the notifier records the token it was handed.
            var notifier = new RecordingNotifier();
            var service = Build(notifier, new RecordingIndex());

            // Capture
            await service.HandleRunCancellationAsync("run-1", CancellationToken.None).ConfigureAwait(false);

            // Assert — cleanup must use a fresh, NOT-already-cancelled token, else
            // NotifyCompletedAsync would no-op and the topic would leak.
            Assert.IsFalse(notifier.LastToken.IsCancellationRequested,
                "Cleanup must pass a fresh token so the topic-close/map-remove path actually runs.");
        }

        [TestMethod]
        public async Task Cleanup_NotifierThrows_DoesNotPropagate()
        {
            // Retrieve — a notifier whose NotifyCompletedAsync (CloseTopic-equivalent)
            // throws; the executor must swallow it so the drain loop survives.
            var notifier = new RecordingNotifier { Throw = true };
            var index = new RecordingIndex();
            var service = Build(notifier, index);

            // Capture — must not throw despite the cleanup failure.
            var rethrow = await service.HandleRunCancellationAsync("run-1", CancellationToken.None)
                .ConfigureAwait(false);

            // Assert — control-stop still returns no-rethrow; the run was still failed.
            Assert.IsFalse(rethrow);
            Assert.AreEqual("Stopped", index.StoppedWith, "The run must still be marked Stopped even if cleanup throws.");
        }

        [TestMethod]
        public async Task PendingRunCancelledViaFacade_ThenDequeued_IsNeverDispatched_AndEndsStopped()
        {
            // Retrieve — a queued run, cancelled through the HTTP facade before the
            // executor registered it (AB#805/#806 tombstone), sharing one registry.
            var notifier = new RecordingNotifier();
            var index = new InMemoryRunIndex(TimeProvider.System);
            var registry = new RunCancellationRegistry(index);
            var dispatcher = new CountingDispatcher();
            var service = Build(notifier, index, registry, dispatcher);
            var runId = index.Register("g", Path.GetTempPath()).RunId;
            var facade = new AQueen.App.Business.Run.RunFacade(
                index,
                new RunQueue(),
                new AQueen.App.Engine.Persistence.RunStore(Path.GetTempPath()),
                registry,
                new AQueen.Tests.Business.Run.StubRunInputAwaiter(),
                AQueen.Tests.Business.Run.StubWorkingDirPolicy.Unconfigured,
                new AQueen.App.Data.Projects.InMemoryProjectStore(TimeProvider.System),
                AQueen.Tests.TestBase.PhaseRecorders.For(new AQueen.App.Engine.Persistence.RunStore(Path.GetTempPath())),
                AQueen.Tests.TestBase.PauseServices.For(index),
                NullLogger<AQueen.App.Business.Run.RunFacade>.Instance);
            var cancel = await facade.CancelAsync(runId).ConfigureAwait(false);

            // Capture — the executor dequeues it.
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert — never dispatched, recorded Stopped with the owner-stop reason (not
            // "Interrupted", which would make it resumable), and the owner cleanup ran.
            Assert.IsTrue(cancel.IsSuccess);
            Assert.AreEqual(0, dispatcher.Calls, "A run cancelled while queued must never be dispatched.");
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreEqual(RunInterruption.StoppedReason, record.Error);
            Assert.AreEqual(1, notifier.Completed.Count, "The completion/topic cleanup must run exactly once.");
            Assert.AreEqual(RunInterruption.StoppedReason, notifier.Completed[0].Status);
        }

        // AB#852: a cancelled delegate that could not restore the protected files leaves a
        // tampered sandbox. A host shutdown fails the run instead of leaving it Interrupted for
        // a resume, and the shutdown still propagates.
        [TestMethod]
        public async Task HostShutdown_DelegateRestoreFailed_FailsRun_NotResumable()
        {
            // Retrieve
            var notifier = new RecordingNotifier();
            var index = new InMemoryRunIndex(TimeProvider.System);
            using var host = new CancellationTokenSource();
            var dispatcher = new FaultingDispatcher(host.Cancel, RestoreFailed);
            var service = Build(notifier, index, new RunCancellationRegistry(index), dispatcher);
            var runId = index.Register("g", Path.GetTempPath()).RunId;

            // Capture
            await Assert.ThrowsExactlyAsync<DelegateRestoreFailedCanceledException>(
                () => service.ExecuteRunAsync(runId, host.Token)).ConfigureAwait(false);

            // Assert
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Failed, record.Status);
            Assert.AreEqual(RunInterruption.DelegateRestoreFailedReason, record.Error);
            Assert.IsFalse(RunInterruption.IsLive(record.Status, record.Error), "the run must not be resumable.");
            Assert.AreEqual(1, notifier.Completed.Count);
            Assert.AreEqual("Failed", notifier.Completed[0].Status);
        }

        // AB#852: the same on an owner stop, and when a layer above the delegate wrapped it.
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task OwnerStop_DelegateRestoreFailed_FailsRun_AndDrainContinues(bool wrapped)
        {
            // Retrieve
            var notifier = new RecordingNotifier();
            var index = new InMemoryRunIndex(TimeProvider.System);
            var registry = new RunCancellationRegistry(index);
            string runId = null;
            var dispatcher = new FaultingDispatcher(
                () => registry.Cancel(runId),
                ct => wrapped ? new InvalidOperationException("ant failed", RestoreFailed(ct)) : RestoreFailed(ct));
            var service = Build(notifier, index, registry, dispatcher);
            runId = index.Register("g", Path.GetTempPath()).RunId;

            // Capture — an owner stop does not end the drain loop.
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Failed, record.Status);
            Assert.AreEqual(RunInterruption.DelegateRestoreFailedReason, record.Error);
        }

        // AB#852: a plain cancellation on host shutdown is unchanged: Interrupted, resumable.
        [TestMethod]
        public async Task HostShutdown_PlainCancellation_StaysInterrupted()
        {
            // Retrieve
            var notifier = new RecordingNotifier();
            var index = new InMemoryRunIndex(TimeProvider.System);
            using var host = new CancellationTokenSource();
            var dispatcher = new FaultingDispatcher(host.Cancel, ct => new OperationCanceledException(ct));
            var service = Build(notifier, index, new RunCancellationRegistry(index), dispatcher);
            var runId = index.Register("g", Path.GetTempPath()).RunId;

            // Capture
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => service.ExecuteRunAsync(runId, host.Token)).ConfigureAwait(false);

            // Assert
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreEqual(RunInterruption.InterruptedReason, record.Error);
            Assert.AreEqual(0, notifier.Completed.Count);
        }

        private static DelegateRestoreFailedCanceledException RestoreFailed(CancellationToken ct)
            => new("protected path restore failed: aqueen-fixture.json (denied)", ["aqueen-fixture.json (denied)"], new OperationCanceledException(ct), ct);

        private static RunExecutionService Build(IRunCompletionNotifier notifier, IRunIndex index)
            => Build(notifier, index, new RunCancellationRegistry(index), new ThrowingDispatcher());

        private static RunExecutionService Build(
            IRunCompletionNotifier notifier, IRunIndex index, IRunCancellationRegistry registry, IRunModeDispatcher dispatcher)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => notifier);
            var provider = services.BuildServiceProvider();

            return new RunExecutionService(
                new RunQueue(),
                provider.GetRequiredService<IServiceScopeFactory>(),
                index,
                registry,
                dispatcher,
                AQueen.Tests.Business.Run.StubWorkingDirPolicy.Unconfigured,
                NullLogger<RunExecutionService>.Instance);
        }

        // These tests drive HandleRunCancellationAsync directly, never the dispatch
        // path, so the dispatcher must never be invoked.
        private sealed class ThrowingDispatcher : IRunModeDispatcher
        {
            public Task<Outcome> DispatchAsync(
                AQueen.Types.Enums.RunMode mode, AQueen.Types.Ids.Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
                => throw new NotSupportedException("Dispatch must not run on the cancellation path.");
        }

        // Cancels (host or run) mid-dispatch, then throws what a cancelled delegate would.
        private sealed class FaultingDispatcher(Action cancel, Func<CancellationToken, Exception> fault) : IRunModeDispatcher
        {
            public Task<Outcome> DispatchAsync(
                AQueen.Types.Enums.RunMode mode, AQueen.Types.Ids.Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
            {
                cancel();
                throw fault(ct);
            }
        }

        // Counts dispatches; a pre-cancelled run must never reach it.
        private sealed class CountingDispatcher : IRunModeDispatcher
        {
            public int Calls { get; private set; }

            public Task<Outcome> DispatchAsync(
                AQueen.Types.Enums.RunMode mode, AQueen.Types.Ids.Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
            {
                Calls++;
                throw new NotSupportedException("Dispatch must not run for a run cancelled while queued.");
            }
        }

        // Records NotifyCompleted calls + the token handed to cleanup; can throw to
        // simulate a CloseTopic failure on the cancel path.
        private sealed class RecordingNotifier : IRunCompletionNotifier
        {
            public List<(string RunId, string Status, string Verdict)> Completed { get; } = [];

            public CancellationToken LastToken { get; private set; }

            public bool Throw { get; set; }

            public void Register(string aqueenRunId, string goal)
            {
            }

            public Task NotifyCompletedAsync(string aqueenRunId, string status, string verdict, CancellationToken ct)
            {
                LastToken = ct;
                if (Throw)
                {
                    throw new InvalidOperationException("Simulated CloseTopic failure.");
                }

                Completed.Add((aqueenRunId, status, verdict));
                return Task.CompletedTask;
            }
        }

        // Minimal IRunIndex recording only the Fail(status) the cancel path uses.
        private sealed class RecordingIndex : IRunIndex
        {
            public string FailedWith { get; private set; }

            public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, AQueen.Types.Enums.RunMode mode = AQueen.Types.Enums.RunMode.Governed, string projectId = null, AQueen.Types.Enums.RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, AQueen.Types.Enums.TaskKind kind = AQueen.Types.Enums.TaskKind.FixBug)
                => throw new NotSupportedException();

            public RunRecord FindByIdempotencyKey(string idempotencyKey) => throw new NotSupportedException();

            public RunRecord Get(string runId) => null;

            public IReadOnlyList<RunRecord> GetAll() => [];

            public bool MarkRunning(string runId) => true;

            public bool Complete(string runId, Outcome outcome) => true;

            public bool Fail(string runId, string error, RunStatus? expected = null)
            {
                FailedWith = error;
                return true;
            }

            public string StoppedWith { get; private set; }

            public bool MarkStopped(string runId, string reason, RunStatus? expected = null)
            {
                StoppedWith = reason;
                return true;
            }

            public bool MarkPaused(string runId, RunPause pause) => throw new NotSupportedException();

            public bool ResumePaused(string runId) => throw new NotSupportedException();

            public bool ReturnToPaused(string runId) => throw new NotSupportedException();

            public bool TryCountResume(string runId, int maxResumes) => throw new NotSupportedException();

            public bool RecordAcceptance(string runId, AQueen.Types.Acceptance.RunAcceptanceSummary summary, bool onlyIfUnrecorded = false) => throw new NotSupportedException();

            public bool RecordShip(string runId, RunShip ship, AQueen.Messages.ShipState? expected) => throw new NotSupportedException();
        }
    }
}
