using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#555: the executor must branch on the run's persisted RunMode and route
    // through the execution seam — Governed -> the governed orchestrator,
    // APrime -> the ungoverned baseline, and an unrecognized mode -> a recorded
    // failure (never a silent governed run). The branch is exercised through a
    // recording IRunModeDispatcher so the assertion is about which mode the
    // executor selected, without standing up the full Queen graph.
    [TestClass]
    public class RunExecutionServiceRunModeTests
    {
        [TestMethod]
        public async Task ExecuteRun_APrimeRecord_DispatchesAPrime()
        {
            var dispatcher = new RecordingDispatcher();
            var index = new InMemoryRunIndex(TimeProvider.System);
            var record = index.Register("goal", WorkingDir(), domain: null, mode: RunMode.APrime);
            var service = Build(dispatcher, index);

            await service.ExecuteRunAsync(record.RunId, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(RunMode.APrime, dispatcher.DispatchedMode,
                "An APrime record must route to the ungoverned baseline, not Queen.");
            Assert.AreEqual(RunStatus.Succeeded, index.Get(record.RunId).Status);
        }

        [TestMethod]
        public async Task ExecuteRun_GovernedRecord_DispatchesGoverned()
        {
            var dispatcher = new RecordingDispatcher();
            var index = new InMemoryRunIndex(TimeProvider.System);
            var record = index.Register("goal", WorkingDir(), domain: null, mode: RunMode.Governed);
            var service = Build(dispatcher, index);

            await service.ExecuteRunAsync(record.RunId, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(RunMode.Governed, dispatcher.DispatchedMode);
        }

        [TestMethod]
        public async Task ExecuteRun_DefaultRegister_DispatchesGoverned()
        {
            var dispatcher = new RecordingDispatcher();
            var index = new InMemoryRunIndex(TimeProvider.System);
            var record = index.Register("goal", WorkingDir());
            var service = Build(dispatcher, index);

            await service.ExecuteRunAsync(record.RunId, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(RunMode.Governed, dispatcher.DispatchedMode,
                "A run registered without an explicit mode must execute governed (back-compat).");
        }

        [TestMethod]
        public async Task ExecuteRun_UnsupportedMode_RecordsFailureNotGovernedRun()
        {
            var dispatcher = new FailLoudDispatcher();
            var index = new InMemoryRunIndex(TimeProvider.System);
            var record = index.Register("goal", WorkingDir(), domain: null, mode: RunMode.Governed);
            var service = Build(dispatcher, index);

            await service.ExecuteRunAsync(record.RunId, CancellationToken.None).ConfigureAwait(false);

            var read = index.Get(record.RunId);
            Assert.AreEqual(RunStatus.Failed, read.Status,
                "A fail-loud dispatch must leave the run Failed, never a completed governed run.");
            StringAssert.Contains(read.Error, "not implemented");
        }

        private static string WorkingDir() => Path.GetTempPath();

        private static RunExecutionService Build(IRunModeDispatcher dispatcher, IRunIndex index)
        {
            var services = new ServiceCollection();
            services.AddScoped<IRunCompletionNotifier>(_ => new NoopNotifier());
            var provider = services.BuildServiceProvider();

            return new RunExecutionService(
                new RunQueue(),
                provider.GetRequiredService<IServiceScopeFactory>(),
                index,
                new RunCancellationRegistry(index),
                dispatcher,
                AQueen.Tests.Business.Run.StubWorkingDirPolicy.Unconfigured,
                NullLogger<RunExecutionService>.Instance);
        }

        // Records the mode it was dispatched with and returns a success Outcome so
        // the executor walks its completion path.
        private sealed class RecordingDispatcher : IRunModeDispatcher
        {
            public RunMode? DispatchedMode { get; private set; }

            public Task<Outcome> DispatchAsync(
                RunMode mode, Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
            {
                DispatchedMode = mode;
                return Task.FromResult(new Outcome(
                    RunId: runId,
                    ContractId: Ulid.New(),
                    TaskId: Ulid.New(),
                    Result: OutcomeResult.Success,
                    TotalSteps: 0,
                    TotalDurationMs: 0,
                    TotalUsage: null,
                    SuccessCriteria: [],
                    CriticVerdict: CriticVerdict.Pass,
                    CriticNotes: null,
                    FailureHandling: null));
            }
        }

        // Mirrors RunModeDispatcher's fail-loud arm without resolving orchestrators.
        private sealed class FailLoudDispatcher : IRunModeDispatcher
        {
            public Task<Outcome> DispatchAsync(
                RunMode mode, Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
                => throw new NotSupportedException($"RunMode '{mode}' is not implemented (naked path A is AB#527).");
        }

        private sealed class NoopNotifier : IRunCompletionNotifier
        {
            public void Register(string aqueenRunId, string goal)
            {
            }

            public Task NotifyCompletedAsync(string aqueenRunId, string status, string verdict, CancellationToken ct)
                => Task.CompletedTask;
        }
    }
}
