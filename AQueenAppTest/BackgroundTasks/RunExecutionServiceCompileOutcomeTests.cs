using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Exceptions;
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
    // ADR-0022 Phase 4 (AB#766): how the executor ends a Live run the compiler did not let start.
    // A refusal is Failed with the machine-readable reason code as the run's error and the owner
    // told; an unanswered clarify is Stopped (clarify_timeout), never Failed and never resumable.
    [TestClass]
    public class RunExecutionServiceCompileOutcomeTests
    {
        [TestMethod]
        public async Task RefusedRun_EndsFailed_WithTheReasonCode_AndTheOwnerIsTold()
        {
            // Retrieve
            var index = new InMemoryRunIndex(TimeProvider.System);
            var record = index.Register("goal", Path.GetTempPath());
            var notifier = new RecordingNotifier();
            var service = Build(new ThrowingDispatcher(new ContractRefusedException(CompileRefusalCode.GovernanceWeakening, "intent asks to weaken governance")), index, notifier);

            // Capture
            await service.ExecuteRunAsync(record.RunId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var read = index.Get(record.RunId);
            Assert.AreEqual(RunStatus.Failed, read.Status);
            StringAssert.StartsWith(read.Error, "compile_refused:governance_weakening:");
            var notice = notifier.Completed.Single();
            Assert.AreEqual("Failed", notice.Status);
            StringAssert.Contains(notice.Verdict, "governance_weakening");
        }

        [TestMethod]
        public async Task ClarifyTimedOut_EndsStopped_AsAFinalNotResumableStop()
        {
            // Retrieve
            var index = new InMemoryRunIndex(TimeProvider.System);
            var record = index.Register("goal", Path.GetTempPath());
            var notifier = new RecordingNotifier();
            var service = Build(new ThrowingDispatcher(new ClarifyTimedOutException(1, new TimeoutException("no answer"))), index, notifier);

            // Capture
            await service.ExecuteRunAsync(record.RunId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var read = index.Get(record.RunId);
            Assert.AreEqual(RunStatus.Stopped, read.Status);
            Assert.AreEqual(RunInterruption.ClarifyTimedOutReason, read.Error);
            Assert.IsFalse(RunInterruption.IsLive(read.Status, read.Error), "a clarify timeout is a final stop, not a resumable interruption");
            var notice = notifier.Completed.Single();
            Assert.AreEqual("Stopped", notice.Status);
            StringAssert.Contains(notice.Verdict, RunInterruption.ClarifyTimedOutReason);
        }

        [TestMethod]
        public async Task ClarifyUndelivered_EndsStopped_WithTheUndeliverableReason()
        {
            // Retrieve — AB#866: the clarify question never reached the owner (Comms unreachable).
            var index = new InMemoryRunIndex(TimeProvider.System);
            var record = index.Register("goal", Path.GetTempPath());
            var notifier = new RecordingNotifier();
            var undelivered = new ClarifyTimedOutException(1, new QuestionUndeliveredException("Comms unreachable"), undelivered: true);
            var service = Build(new ThrowingDispatcher(undelivered), index, notifier);

            // Capture
            await service.ExecuteRunAsync(record.RunId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var read = index.Get(record.RunId);
            Assert.AreEqual(RunStatus.Stopped, read.Status);
            Assert.AreEqual(RunInterruption.ClarifyUndeliverableReason, read.Error);
            Assert.IsFalse(RunInterruption.IsLive(read.Status, read.Error), "an undelivered clarify is a final stop, not a resumable interruption");
            var notice = notifier.Completed.Single();
            Assert.AreEqual("Stopped", notice.Status);
            StringAssert.Contains(notice.Verdict, RunInterruption.ClarifyUndeliverableReason);
        }

        private static RunExecutionService Build(IRunModeDispatcher dispatcher, IRunIndex index, RecordingNotifier notifier)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IRunCompletionNotifier>(notifier);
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

        private sealed class ThrowingDispatcher(Exception toThrow) : IRunModeDispatcher
        {
            public Task<Outcome> DispatchAsync(
                RunMode mode, Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
                => Task.FromException<Outcome>(toThrow);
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
