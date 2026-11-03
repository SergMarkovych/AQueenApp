using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Tests.Business.Run;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#824: every path that stops or fails a run records why, as a RunStopReason, beside the
    // unchanged Error text. Each test drives one writer the way production reaches it (the
    // executor's drive, the HTTP stop, the pause service, the startup pass) against the real
    // in-memory run index, then reads the persisted reason back.
    [TestClass]
    public class RunStopReasonWriterTests
    {
        private string _runsRoot;
        private RunStore _store;
        private InMemoryRunIndex _index;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-stopreason-{Guid.NewGuid():N}");
            _store = SignedRunStores.Create(_runsRoot);
            _index = new InMemoryRunIndex(TimeProvider.System);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_runsRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup; a leaked temp folder is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // As above.
            }
        }

        [TestMethod]
        public async Task Executor_OwnerStopMidDrive_RecordsOwner()
        {
            // Arrange — the owner's stop cancels the run's token while it is dispatched.
            var registry = new RunCancellationRegistry(_index);
            string runId = null;
            var service = Executor(registry, new FaultingDispatcher(() => registry.Cancel(runId), ct => new OperationCanceledException(ct)));
            runId = _index.Register("g", Path.GetTempPath()).RunId;

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertEnded(runId, RunStatus.Stopped, RunInterruption.StoppedReason, RunStopReason.Owner);
        }

        [TestMethod]
        public async Task Executor_HostShutdownMidDrive_RecordsHostRestart()
        {
            // Arrange
            using var host = new CancellationTokenSource();
            var service = Executor(new RunCancellationRegistry(_index), new FaultingDispatcher(host.Cancel, ct => new OperationCanceledException(ct)));
            var runId = _index.Register("g", Path.GetTempPath()).RunId;

            // Act
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => service.ExecuteRunAsync(runId, host.Token)).ConfigureAwait(false);

            // Assert
            AssertEnded(runId, RunStatus.Stopped, RunInterruption.InterruptedReason, RunStopReason.HostRestart);
        }

        [TestMethod]
        public async Task Executor_DelegateRestoreFailed_RecordsDelegateRestoreFailed()
        {
            // Arrange
            var registry = new RunCancellationRegistry(_index);
            string runId = null;
            var service = Executor(registry, new FaultingDispatcher(
                () => registry.Cancel(runId),
                ct => new DelegateRestoreFailedCanceledException("restore failed", ["a.json (denied)"], new OperationCanceledException(ct), ct)));
            runId = _index.Register("g", Path.GetTempPath()).RunId;

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertEnded(runId, RunStatus.Failed, RunInterruption.DelegateRestoreFailedReason, RunStopReason.DelegateRestoreFailed);
        }

        [TestMethod]
        [DataRow(false, RunInterruption.ClarifyTimedOutReason)]
        [DataRow(true, RunInterruption.ClarifyUndeliverableReason)]
        public async Task Executor_ClarifyTimedOut_RecordsNoAnswer(bool undelivered, string error)
        {
            // Arrange
            var service = Executor(new RunCancellationRegistry(_index), new FaultingDispatcher(
                () => { }, _ => new ClarifyTimedOutException(1, new TimeoutException(), undelivered)));
            var runId = _index.Register("g", Path.GetTempPath()).RunId;

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertEnded(runId, RunStatus.Stopped, error, RunStopReason.NoAnswer);
        }

        [TestMethod]
        public async Task Executor_DispatchThrows_RecordsError()
        {
            // Arrange
            var service = Executor(new RunCancellationRegistry(_index), new FaultingDispatcher(() => { }, _ => new InvalidOperationException("boom")));
            var runId = _index.Register("g", Path.GetTempPath()).RunId;

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertEnded(runId, RunStatus.Failed, "boom", RunStopReason.Error);
        }

        [TestMethod]
        public async Task Executor_JournalFailsVerification_RecordsError()
        {
            // Arrange
            var service = Executor(new RunCancellationRegistry(_index), new FaultingDispatcher(() => { }, _ => new JournalVerificationException("forged line")));
            var runId = _index.Register("g", Path.GetTempPath()).RunId;

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertEnded(runId, RunStatus.Failed, RunInterruption.JournalFailedReason, RunStopReason.Error);
        }

        [TestMethod]
        [DataRow(WorkingDirVerdict.OutsideRoots, RunsRootOverlap.Clear)]
        [DataRow(WorkingDirVerdict.Allowed, RunsRootOverlap.Overlaps)]
        [DataRow(WorkingDirVerdict.Allowed, RunsRootOverlap.Unresolvable)]
        public async Task Executor_WorkingDirRefused_RecordsWorkingDirRefused(WorkingDirVerdict verdict, RunsRootOverlap overlap)
        {
            // Arrange — AB#809/#820: the executor re-checks the folder before every drive.
            var service = Executor(new RunCancellationRegistry(_index), new ResultDispatcher(null), new StubWorkingDirPolicy(verdict, overlap));
            var runId = _index.Register("g", Path.GetTempPath()).RunId;

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Failed, record.Status);
            Assert.IsFalse(string.IsNullOrEmpty(record.Error), "the refusal text stays the Error");
            Assert.AreEqual(RunStopReason.WorkingDirRefused, record.StopReason);
        }

        [TestMethod]
        [DataRow(StopCondition.CostBudgetExceeded, RunStopReason.BudgetCost)]
        [DataRow(StopCondition.MaxStepsExceeded, RunStopReason.BudgetSteps)]
        [DataRow(StopCondition.TokenBudgetExceeded, RunStopReason.BudgetTokens)]
        [DataRow(StopCondition.TimeoutExceeded, RunStopReason.Timeout)]
        public async Task Executor_EngineStopsOnAContractLimit_RecordsItsReason(StopCondition condition, RunStopReason expected)
        {
            // Arrange — the engine ends the run on the limit with a Stopped outcome.
            var runId = _index.Register("g", Path.GetTempPath()).RunId;
            var service = Executor(new RunCancellationRegistry(_index), new ResultDispatcher(OutcomeOf(runId, OutcomeResult.Stopped, condition)));

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreEqual(expected, record.StopReason);
        }

        [TestMethod]
        public async Task Executor_SucceededRun_HasNoStopReason()
        {
            // Arrange
            var runId = _index.Register("g", Path.GetTempPath()).RunId;
            var service = Executor(new RunCancellationRegistry(_index), new ResultDispatcher(OutcomeOf(runId, OutcomeResult.Success, condition: null)));

            // Act
            await service.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Succeeded, _index.Get(runId).Status);
            Assert.IsNull(_index.Get(runId).StopReason);
        }

        [TestMethod]
        public async Task Facade_StopOfAQueuedRun_RecordsOwner()
        {
            // Arrange
            var runId = _index.Register("g", Path.GetTempPath()).RunId;

            // Act
            var result = await Facade().CancelAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            AssertEnded(runId, RunStatus.Stopped, RunInterruption.StoppedReason, RunStopReason.Owner);
        }

        [TestMethod]
        public async Task Facade_StopOfARunWaitingToResume_RecordsOwner_InPlaceOfHostRestart()
        {
            // Arrange — interrupted by a host shutdown, so its reason is HostRestart until the stop.
            var runId = _index.Register("g", Path.GetTempPath()).RunId;
            _index.MarkRunning(runId);
            _index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);

            // Act
            var result = await Facade().CancelAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            AssertEnded(runId, RunStatus.Stopped, RunInterruption.StoppedReason, RunStopReason.Owner);
        }

        [TestMethod]
        public async Task Facade_StopOfARunningRunWithNoExecutor_RecordsOwner()
        {
            // Arrange — Running in the index, but no executor registered it.
            var runId = _index.Register("g", Path.GetTempPath()).RunId;
            _index.MarkRunning(runId);

            // Act
            var result = await Facade().CancelAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            AssertEnded(runId, RunStatus.Stopped, RunInterruption.StoppedReason, RunStopReason.Owner);
        }

        [TestMethod]
        public async Task PauseService_StopOfAPausedRun_RecordsOwner()
        {
            // Arrange
            var runId = PausedRun(expiresIn: TimeSpan.FromDays(1));

            // Act
            var stopped = await PauseServices.For(_index, _store).StopAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(stopped);
            AssertEnded(runId, RunStatus.Stopped, RunInterruption.StoppedReason, RunStopReason.Owner);
        }

        [TestMethod]
        public async Task PauseService_ExpiredPause_RecordsNoAnswer()
        {
            // Arrange
            var runId = PausedRun(expiresIn: TimeSpan.FromMinutes(-1));

            // Act
            var expired = await PauseServices.For(_index, _store).ExpireDueAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, expired);
            AssertEnded(runId, RunStatus.Stopped, RunInterruption.PauseExpiredReason, RunStopReason.NoAnswer);
        }

        [TestMethod]
        public async Task StartupPass_RunningRunNothingResumes_RecordsHostRestart()
        {
            // Arrange — Running when the host died, with no journal to resume it on.
            var runId = _index.Register("g", "wd").RunId;
            _index.MarkRunning(runId);
            Directory.CreateDirectory(_store.RunDirectory(Ulid.Parse(runId)));

            // Act
            await Resumption().StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertEnded(runId, RunStatus.Failed, RunInterruption.NotResumableReason, RunStopReason.HostRestart);
        }

        [TestMethod]
        public async Task StartupPass_StalePendingRun_RecordsHostRestart()
        {
            // Arrange — AB#838: with a zero window every queued run is stale at startup.
            var runId = _index.Register("g", "wd").RunId;

            // Act
            await Resumption(new RunResumptionOptions { PendingRequeueWindow = TimeSpan.Zero }).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertEnded(runId, RunStatus.Failed, RunInterruption.StalePendingReason, RunStopReason.HostRestart);
        }

        [TestMethod]
        public async Task StartupPass_RunOverTheResumeLimit_RecordsHostRestart()
        {
            // Arrange — AB#882: a resumable run already resumed MaxResumes times.
            var runId = _index.Register("g", "wd").RunId;
            _index.MarkRunning(runId);
            await _store.AppendActivityAsync(
                new ActivityJournalEntry(Ulid.Parse(runId), 0, "baseline", "{}", DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(_index.TryCountResume(runId, 1));

            // Act
            await Resumption(new RunResumptionOptions { MaxResumes = 1 }).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertEnded(runId, RunStatus.Failed, RunInterruption.ResumeLimitReason(1), RunStopReason.HostRestart);
        }

        [TestMethod]
        public async Task StartupPass_PauseThatExpiredWhileTheHostWasDown_RecordsNoAnswer()
        {
            // Arrange
            var runId = PausedRun(expiresIn: TimeSpan.FromMinutes(-1));

            // Act
            await Resumption().StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertEnded(runId, RunStatus.Stopped, RunInterruption.PauseExpiredReason, RunStopReason.NoAnswer);
        }

        [TestMethod]
        public async Task StartupPass_PausedRunWithAnUnsignedJournal_RecordsError()
        {
            // Arrange — AB#849: a journal written without signing does not verify.
            var runId = PausedRun(expiresIn: TimeSpan.FromDays(1));
            await new RunStore(_runsRoot).AppendActivityAsync(
                new ActivityJournalEntry(Ulid.Parse(runId), 0, "baseline", "{}", DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);

            // Act
            await Resumption().StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — an integrity failure, as on a live resume, not a restart.
            AssertEnded(runId, RunStatus.Failed, RunInterruption.JournalFailedReason, RunStopReason.Error);
        }

        [TestMethod]
        public async Task GetRun_CarriesTheStopReason_OnTheWireAsSnakeCase_AndOmitsItWhenUnknown()
        {
            // Arrange
            var stopped = _index.Register("g", Path.GetTempPath()).RunId;
            _index.MarkRunning(stopped);
            _index.Complete(stopped, OutcomeOf(stopped, OutcomeResult.Stopped, StopCondition.CostBudgetExceeded));
            var live = _index.Register("g", Path.GetTempPath()).RunId;
            var facade = Facade();

            // Act
            var stoppedRun = await facade.GetRunAsync(stopped).ConfigureAwait(false);
            var liveRun = await facade.GetRunAsync(live).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStopReason.BudgetCost, stoppedRun.Value.StopReason);
            Assert.IsNull(liveRun.Value.StopReason);
            var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            StringAssert.Contains(System.Text.Json.JsonSerializer.Serialize(stoppedRun.Value, web), "\"stopReason\":\"budget_cost\"");
            Assert.IsFalse(System.Text.Json.JsonSerializer.Serialize(liveRun.Value, web).Contains("stopReason", StringComparison.Ordinal), "an unknown reason is omitted");
        }

        private void AssertEnded(string runId, RunStatus status, string error, RunStopReason reason)
        {
            var record = _index.Get(runId);
            Assert.AreEqual(status, record.Status);
            Assert.AreEqual(error, record.Error, "the Error text is kept as before");
            Assert.AreEqual(reason, record.StopReason);
        }

        private string PausedRun(TimeSpan expiresIn)
        {
            var runId = _index.Register("g", Path.GetTempPath()).RunId;
            _index.MarkRunning(runId);
            var now = DateTimeOffset.UtcNow;
            Assert.IsTrue(_index.MarkPaused(runId, new RunPause(1, "which one?", now.AddDays(-1), now + expiresIn, "tree-1")));
            return runId;
        }

        private RunExecutionService Executor(IRunCancellationRegistry registry, IRunModeDispatcher dispatcher, IWorkingDirPolicy policy = null)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => CompletionNotifiers.None);
            var provider = services.BuildServiceProvider();
            return new RunExecutionService(
                new RunQueue(),
                provider.GetRequiredService<IServiceScopeFactory>(),
                _index,
                registry,
                dispatcher,
                policy ?? StubWorkingDirPolicy.Unconfigured,
                NullLogger<RunExecutionService>.Instance);
        }

        private RunFacade Facade()
            => new(
                _index,
                new RunQueue(),
                _store,
                new RunCancellationRegistry(_index),
                new StubRunInputAwaiter(),
                StubWorkingDirPolicy.Unconfigured,
                new InMemoryProjectStore(TimeProvider.System),
                PhaseRecorders.For(_store),
                PauseServices.For(_index, _store),
                NullLogger<RunFacade>.Instance);

        private RunResumptionService Resumption(RunResumptionOptions options = null)
            => new(
                _index,
                _store,
                new RunQueue(),
                new RunChannelMap(),
                new RunTopicMap(),
                new InMemoryRunBindingStore(TimeProvider.System),
                CompletionNotifiers.None,
                PauseServices.For(_index, _store),
                PhaseRecorders.ScopesFor(_store),
                Options.Create(new InboxConsumerOptions()),
                Options.Create(options ?? new RunResumptionOptions()),
                TimeProvider.System,
                NullLogger<RunResumptionService>.Instance);

        private static Outcome OutcomeOf(string runId, OutcomeResult result, StopCondition? condition) => new(
            RunId: Ulid.Parse(runId),
            ContractId: Ulid.New(),
            TaskId: Ulid.New(),
            Result: result,
            TotalSteps: 1,
            TotalDurationMs: 1,
            TotalUsage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
            SuccessCriteria: [],
            CriticVerdict: CriticVerdict.Pass,
            CriticNotes: "ok",
            FailureHandling: condition is { } stop
                ? new FailureHandling(stop, null, [], null, "snapshot", [], "queen", HealerCandidate: false)
                : null);

        // Runs the cancel hook (owner stop, host shutdown, or nothing), then throws what the
        // stopped or failed dispatch would.
        private sealed class FaultingDispatcher(Action cancel, Func<CancellationToken, Exception> fault) : IRunModeDispatcher
        {
            public Task<Outcome> DispatchAsync(
                RunMode mode, Ulid runId, string goal, string workingDir, DomainContext domain, IServiceProvider scope, CancellationToken ct)
            {
                cancel();
                throw fault(ct);
            }
        }

        // Ends the dispatch with the given outcome; null fails the test if it is reached.
        private sealed class ResultDispatcher(Outcome outcome) : IRunModeDispatcher
        {
            public Task<Outcome> DispatchAsync(
                RunMode mode, Ulid runId, string goal, string workingDir, DomainContext domain, IServiceProvider scope, CancellationToken ct)
                => outcome is null
                    ? throw new AssertFailedException("a refused run must not be dispatched")
                    : Task.FromResult(outcome);
        }
    }
}
