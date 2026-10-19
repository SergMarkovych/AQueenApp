using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Runs;
using AQueen.Messages;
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
                new WorkingDirPolicy(Options.Create(new RunWorkspaceOptions { AllowedWorkingRoots = [.. roots] })),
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
