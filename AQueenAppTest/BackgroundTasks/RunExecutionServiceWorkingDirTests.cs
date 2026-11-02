using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Tests.Business.Run;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#809: a run that never passes RunFacade again — re-enqueued by the resumption
    // scan after a restart — must still be refused when its persisted WorkingDir is
    // outside the (possibly newly configured) allowed roots: Failed with the reason,
    // the owner told, and never dispatched.
    [TestClass]
    public class RunExecutionServiceWorkingDirTests
    {
        private string _allowedRoot;
        private string _outsideDir;

        [TestInitialize]
        public void Setup()
        {
            _allowedRoot = Path.Combine(Path.GetTempPath(), $"aqueen-allowed-{Guid.NewGuid():N}");
            _outsideDir = Path.Combine(Path.GetTempPath(), $"aqueen-other-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_allowedRoot);
            Directory.CreateDirectory(_outsideDir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_allowedRoot, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_outsideDir, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task ResumedRunOutsideAllowedRoots_EndsFailedWithReason_AndIsNeverDispatched()
        {
            // Retrieve — a run interrupted mid-drive (Running) in a dir the roots now exclude.
            var index = new InMemoryRunIndex(TimeProvider.System);
            var runId = index.Register("goal", _outsideDir).RunId;
            index.MarkRunning(runId);
            var dispatcher = new CountingDispatcher();
            var notifier = new RecordingNotifier();
            var cancellation = new RunCancellationRegistry(index);
            var service = Build(index, dispatcher, notifier, cancellation, _allowedRoot);

            // Capture
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, dispatcher.Calls, "a run outside the allowed roots must never be dispatched");
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Failed, record.Status);
            StringAssert.Contains(record.Error, "workingDir is outside the allowed roots");
            StringAssert.Contains(record.Error, _outsideDir);
            Assert.AreEqual(1, notifier.Completed.Count, "the owner must be told the run failed");
            Assert.AreEqual("Failed", notifier.Completed[0].Status);
            StringAssert.Contains(notifier.Completed[0].Verdict, "outside the allowed roots");
        }

        // A Cancel that landed while the refused run was still queued left a tombstone
        // (the index reported it Running); the refusal must not strand it.
        [TestMethod]
        public async Task RefusedRun_CancelledWhileQueued_LeavesNoTombstone_AndEndsFailed()
        {
            // Retrieve
            var index = new InMemoryRunIndex(TimeProvider.System);
            var runId = index.Register("goal", _outsideDir).RunId;
            index.MarkRunning(runId);
            var registry = new RunCancellationRegistry(index);
            registry.Cancel(runId);
            var service = Build(index, new CountingDispatcher(), new RecordingNotifier(), registry, _allowedRoot);

            // Capture
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var laterToken = registry.Register(runId, CancellationToken.None);

            // Assert
            Assert.AreEqual(RunStatus.Failed, index.Get(runId).Status);
            Assert.IsFalse(laterToken.IsCancellationRequested, "the refusal must not leave a stale cancel tombstone");
        }

        // AB#810 order: the refusal persists Failed BEFORE it Unregisters, so a Cancel that
        // lands right after the Unregister sees a terminal run and leaves no tombstone.
        // With Unregister first, that Cancel would see Running and strand one.
        [TestMethod]
        public async Task RefusedRun_CancelLandingRightAfterUnregister_LeavesNoTombstone()
        {
            // Retrieve
            var index = new InMemoryRunIndex(TimeProvider.System);
            var runId = index.Register("goal", _outsideDir).RunId;
            index.MarkRunning(runId);
            var registry = new RunCancellationRegistry(index);
            var racing = new CancelAfterUnregisterRegistry(registry);
            var service = Build(index, new CountingDispatcher(), new RecordingNotifier(), racing, _allowedRoot);

            // Capture
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var laterToken = registry.Register(runId, CancellationToken.None);

            // Assert
            Assert.AreEqual(1, racing.RacedCancels, "the race must actually have been exercised");
            Assert.AreEqual(RunStatus.Failed, index.Get(runId).Status);
            Assert.IsFalse(laterToken.IsCancellationRequested, "a Cancel racing the refusal must not leave a stale tombstone");
        }

        // AB#820: a resumed run never passes RunFacade again, so the drive refuses a persisted
        // WorkingDir that holds the runs root, guard off included.
        [TestMethod]
        public async Task ResumedRunInFolderHoldingRunsRoot_EndsFailed_AndIsNeverDispatched_GuardOff()
        {
            // Retrieve — the runs root sits inside the run's folder; no allowed roots configured.
            var runsRoot = RunsRootPath.Resolve(new RunsRootOptions { Root = Path.Combine(_outsideDir, "runs") });
            var index = new InMemoryRunIndex(TimeProvider.System);
            var runId = index.Register("goal", _outsideDir).RunId;
            index.MarkRunning(runId);
            var dispatcher = new CountingDispatcher();
            var notifier = new RecordingNotifier();
            var service = Build(index, dispatcher, notifier, new RunCancellationRegistry(index), runsRoot);

            // Capture
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, dispatcher.Calls, "a run in a folder holding its own records must never be dispatched");
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Failed, record.Status);
            Assert.AreEqual(
                $"This folder contains AQueen's own run records ({runsRoot.Full}), so a run can't work in it. Choose a different folder, or set Runs:Root outside it.",
                record.Error);
            Assert.AreEqual(1, notifier.Completed.Count, "the owner must be told the run failed");
        }

        // AB#820: a persisted WorkingDir that cannot be resolved is refused with its own
        // reason, not as one that holds the run records.
        [TestMethod]
        public async Task ResumedRunWithUnresolvableFolder_EndsFailedWithItsOwnReason_GuardOff()
        {
            // Retrieve — a blank persisted folder; no allowed roots configured.
            var index = new InMemoryRunIndex(TimeProvider.System);
            var runId = index.Register("goal", "").RunId;
            index.MarkRunning(runId);
            var dispatcher = new CountingDispatcher();
            var notifier = new RecordingNotifier();
            var service = Build(index, dispatcher, notifier, new RunCancellationRegistry(index));

            // Capture
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, dispatcher.Calls, "an unresolvable folder must never be dispatched");
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Failed, record.Status);
            Assert.AreEqual("The run has no folder recorded, so it can't continue.", record.Error);
            Assert.AreEqual(1, notifier.Completed.Count, "the owner must be told the run failed");
        }

        [TestMethod]
        public async Task RunInsideAllowedRoot_IsDispatched()
        {
            // Retrieve
            var index = new InMemoryRunIndex(TimeProvider.System);
            var runId = index.Register("goal", _allowedRoot).RunId;
            var dispatcher = new CountingDispatcher();
            var service = Build(index, dispatcher, new RecordingNotifier(), new RunCancellationRegistry(index), _allowedRoot);

            // Capture
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert — the guard is not in the way of an allowed run.
            Assert.AreEqual(1, dispatcher.Calls);
        }

        private static RunExecutionService Build(
            IRunIndex index, IRunModeDispatcher dispatcher, IRunCompletionNotifier notifier,
            IRunCancellationRegistry cancellation, params string[] roots)
            => Build(index, dispatcher, notifier, cancellation, StubWorkingDirPolicy.TestRunsRoot, roots);

        private static RunExecutionService Build(
            IRunIndex index, IRunModeDispatcher dispatcher, IRunCompletionNotifier notifier,
            IRunCancellationRegistry cancellation, RunsRootPath runsRoot, params string[] roots)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => notifier);
            var provider = services.BuildServiceProvider();

            return new RunExecutionService(
                new RunQueue(),
                provider.GetRequiredService<IServiceScopeFactory>(),
                index,
                cancellation,
                dispatcher,
                new WorkingDirPolicy(Options.Create(new RunWorkspaceOptions { AllowedWorkingRoots = [.. roots] }), runsRoot),
                NullLogger<RunExecutionService>.Instance);
        }

        // Counts dispatches and fails the run so the executor's failure path is walked
        // without standing up the Queen graph.
        private sealed class CountingDispatcher : IRunModeDispatcher
        {
            public int Calls { get; private set; }

            public Task<Outcome> DispatchAsync(
                RunMode mode, Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
            {
                Calls++;
                throw new NotSupportedException("dispatched");
            }
        }

        // Delegates to the real registry and fires a Cancel immediately after every
        // Unregister: a deterministic stand-in for /control stop landing in that window.
        private sealed class CancelAfterUnregisterRegistry(IRunCancellationRegistry inner) : IRunCancellationRegistry
        {
            public int RacedCancels { get; private set; }

            public CancellationToken Register(string runId, CancellationToken hostToken) => inner.Register(runId, hostToken);

            public void Cancel(string runId) => inner.Cancel(runId);

            public bool IsRegistered(string runId) => inner.IsRegistered(runId);

            public void Unregister(string runId)
            {
                inner.Unregister(runId);
                RacedCancels++;
                inner.Cancel(runId);
            }
        }

        private sealed class RecordingNotifier : IRunCompletionNotifier
        {
            public List<(string RunId, string Status, string Verdict)> Completed { get; } = [];

            public void Register(string aqueenRunId, string goal)
            {
            }

            public Task NotifyCompletedAsync(string aqueenRunId, string status, string verdict, CancellationToken ct)
            {
                Completed.Add((aqueenRunId, status, verdict));
                return Task.CompletedTask;
            }
        }
    }
}
