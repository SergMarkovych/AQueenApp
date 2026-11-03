using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#577: the executor must drive any one runId at most once concurrently in
    // this process. A resumption re-enqueue of a still-executing run has the same
    // on-disk signature as an interrupted run, so without an in-flight guard a
    // second presentation of the same runId would start a second concurrent drive.
    // The guard is exercised through the real ExecuteRunAsync seam with a
    // controllable fake drive held in-flight while the second presentation runs.
    [TestClass]
    public class RunExecutionServiceGuardTests
    {
        [TestMethod]
        public async Task SameRunId_PresentedTwiceWhileInFlight_DrivenExactlyOnce()
        {
            // Retrieve — a service whose drive blocks on a gate so the first drive
            // is held in-flight while the second presentation is attempted.
            using var gate = new ManualResetEventSlim(false);
            var index = new RecordingIndex("run-1");
            var service = BuildGated(index, gate);

            // Capture — start the first drive; wait until it is actually in-flight
            // (the fake signals on entry), then present the SAME runId a second time.
            var first = service.ExecuteRunAsync("run-1", CancellationToken.None);
            Assert.IsTrue(service.Entered.Wait(TimeSpan.FromSeconds(5)),
                "The first drive must reach the fake before the second presentation.");

            var second = service.ExecuteRunAsync("run-1", CancellationToken.None);

            // The second presentation must return immediately (skipped by the guard),
            // even though the first drive is still blocked in-flight.
            Assert.IsTrue(second.IsCompleted,
                "The duplicate presentation must be skipped and return without driving.");

            // Release the held drive and let the first complete.
            gate.Set();
            await first.ConfigureAwait(false);
            await second.ConfigureAwait(false);

            // Assert — exactly one drive ran for the runId.
            Assert.AreEqual(1, service.DriveCount,
                "The same runId presented twice while in-flight must be driven exactly once.");
        }

        [TestMethod]
        public async Task SameRunId_PresentedAgainAfterCompletion_DrivenEachTime()
        {
            // Retrieve — the guard is for CONCURRENT re-drive only; a sequential
            // re-presentation (e.g. a legitimately new run of the same id later)
            // must not be permanently blocked. Removal in finally proves this.
            using var gate = new ManualResetEventSlim(true);
            var index = new RecordingIndex("run-1");
            var service = BuildGated(index, gate);

            // Capture — two sequential presentations, each allowed to complete.
            await service.ExecuteRunAsync("run-1", CancellationToken.None).ConfigureAwait(false);
            await service.ExecuteRunAsync("run-1", CancellationToken.None).ConfigureAwait(false);

            // Assert — both drove because the first released the in-flight claim.
            Assert.AreEqual(2, service.DriveCount,
                "Sequential presentations must each drive once (claim released in finally).");
        }

        [TestMethod]
        public async Task InterruptedRun_ReEnqueuedForResume_IsDriven()
        {
            // Retrieve — a run stopped by host shutdown: RunResumptionService.IsResumable
            // re-enqueues exactly this signature, so the executor must drive it again.
            using var gate = new ManualResetEventSlim(true);
            var index = new InMemoryRunIndex(TimeProvider.System);
            var record = index.Register("g", "w");
            index.MarkStopped(record.RunId, RunInterruption.InterruptedReason, AQueen.Types.Enums.RunStopReason.HostRestart);
            var service = BuildGated(index, gate);

            // Capture
            await service.ExecuteRunAsync(record.RunId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, service.DriveCount, "A Stopped/Interrupted run re-enqueued for resume must be driven.");
        }

        private static GatedExecutionService BuildGated(IRunIndex index, ManualResetEventSlim gate)
        {
            var provider = new ServiceCollection().BuildServiceProvider();
            return new GatedExecutionService(
                new RunQueue(),
                provider.GetRequiredService<IServiceScopeFactory>(),
                index,
                new RunCancellationRegistry(index),
                new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance),
                NullLogger<RunExecutionService>.Instance,
                gate);
        }

        // Overrides only the drive seam: counts drives and blocks on the gate so a
        // drive can be held in-flight. Signals Entered when the drive begins.
        private sealed class GatedExecutionService(
            RunQueue queue,
            IServiceScopeFactory scopeFactory,
            IRunIndex runIndex,
            IRunCancellationRegistry cancellation,
            IRunModeDispatcher dispatcher,
            ILogger<RunExecutionService> logger,
            ManualResetEventSlim gate)
            : RunExecutionService(queue, scopeFactory, runIndex, cancellation, dispatcher, AQueen.Tests.Business.Run.StubWorkingDirPolicy.Unconfigured, logger)
        {
            private int _driveCount;

            public ManualResetEventSlim Entered { get; } = new(false);

            public int DriveCount => Volatile.Read(ref _driveCount);

            internal override Task DriveRunAsync(string runId, RunRecord record, CancellationToken stoppingToken)
            {
                Interlocked.Increment(ref _driveCount);
                Entered.Set();
                // Block on a pool thread, not synchronously: the drive must return a
                // PENDING task so the caller (ExecuteRunAsync) yields and the test can
                // present the same runId a second time while this drive is in-flight.
                return Task.Run(() => gate.Wait(stoppingToken), stoppingToken);
            }
        }

        // Minimal IRunIndex returning a fixed record for the configured runId so
        // ExecuteRunAsync passes the null-record guard and reaches the in-flight guard.
        private sealed class RecordingIndex(string runId) : IRunIndex
        {
            private readonly RunRecord _record = new()
            {
                RunId = runId,
                Goal = "g",
                WorkingDir = "w",
                CreatedAt = DateTimeOffset.UtcNow,
                Status = RunStatus.Running,
            };

            public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, AQueen.Types.Enums.RunMode mode = AQueen.Types.Enums.RunMode.Governed, string projectId = null, AQueen.Types.Enums.RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, AQueen.Types.Enums.TaskKind kind = AQueen.Types.Enums.TaskKind.FixBug)
                => throw new NotSupportedException();

            public RunRecord FindByIdempotencyKey(string idempotencyKey) => throw new NotSupportedException();

            public RunRecord Get(string id) => id == _record.RunId ? _record : null;

            public IReadOnlyList<RunRecord> GetAll() => [_record];

            public bool MarkRunning(string id) => true;

            public bool Complete(string id, Outcome outcome) => true;

            public bool Fail(string id, string error, AQueen.Types.Enums.RunStopReason stopReason, RunStatus? expected = null) => true;

            public bool MarkStopped(string id, string reason, AQueen.Types.Enums.RunStopReason stopReason, RunStatus? expected = null) => true;

            public bool MarkPaused(string id, RunPause pause) => throw new NotSupportedException();

            public bool ResumePaused(string id) => throw new NotSupportedException();

            public bool TryCountResume(string runId, int maxResumes) => throw new NotSupportedException();

            public bool RecordAcceptance(string runId, AQueen.Types.Acceptance.RunAcceptanceSummary summary, bool onlyIfUnrecorded = false) => throw new NotSupportedException();

            public bool RecordShip(string runId, RunShip ship, AQueen.Messages.ShipState? expected) => throw new NotSupportedException();
        }
    }
}
