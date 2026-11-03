using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Tests.Business.Run;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Comms.Dto;
using Comms.Helper;
using Comms.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // ADR-0021 phase 2: Comms acks by eviction and AQueen restarts from cursor "", so
    // the last poll batch is delivered again after a restart. Each "process" is a fresh
    // DI graph (fresh consumer, maps and Comms double) over the same SQLite file, with
    // the real run facade, starter, run index and receipt store, so only what was
    // persisted carries across.
    [TestClass]
    public class InboxReplayRestartTests
    {
        private const string Channel = "project-a";
        private const string RunKey = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private string _runsRoot;
        private string _workingDir;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-replay-{Guid.NewGuid():N}.db");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-replay-runs-{Guid.NewGuid():N}");
            _workingDir = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-replay-wd-").FullName);
            _options = new DbContextOptionsBuilder<AQueenContext>().UseSqlite($"Data Source={_dbPath}").Options;
            using var context = new AQueenContext(_options);
            context.Database.Migrate();
        }

        [TestCleanup]
        public void Cleanup()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                File.Delete(_dbPath);
                if (Directory.Exists(_runsRoot))
                {
                    Directory.Delete(_runsRoot, recursive: true);
                }

                Directory.Delete(_workingDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp files.
            }
        }

        [TestMethod]
        public async Task ReplayedGoal_AfterRestart_CreatesExactlyOneRun()
        {
            // Arrange — process 1 starts the run; the host dies before a later poll acks it.
            var goal = Goal("ship the feature");
            var first = StartProcess(RecordingCommsClient.Poll("c1", goal));
            await first.DrainAsync().ConfigureAwait(false);

            // Act — process 2 is handed the same message again.
            var second = StartProcess(RecordingCommsClient.Poll("c1", goal));
            await second.DrainAsync().ConfigureAwait(false);

            // Assert
            var run = second.Index.GetAll().Single();
            Assert.AreEqual("ship the feature", run.Goal);
            Assert.AreEqual(run.RunId, second.Receipts.Get(goal.Id).RunId);
            Assert.AreEqual(1, StartAcks(first.Comms));
            Assert.AreEqual(0, StartAcks(second.Comms), "the replay must not ack a second start");
            Assert.AreEqual(0, second.Comms.Notifications.Count);
        }

        [TestMethod]
        public async Task ReplayedAnswer_AfterRestart_IsNotAppliedToTheResumedRunsNextQuestion()
        {
            // Arrange — process 1 applies the answer; the host dies before a later poll acks it.
            var answer = Answer("use the staging db");
            var first = StartProcess(RecordingCommsClient.Poll("c1", answer));
            await first.DrainAsync().ConfigureAwait(false);

            // Act — process 2: the resumed run is parked on a new question; the old answer
            // comes back, then the owner's real answer to the new question.
            var fresh = Answer("yes, deploy");
            var second = StartProcess(RecordingCommsClient.Poll("c1", answer, fresh));
            await second.DrainAsync().ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { (RunKey, "use the staging db") }, first.Awaiter.Applied);
            CollectionAssert.AreEqual(new[] { (RunKey, "yes, deploy") }, second.Awaiter.Applied,
                "the replayed answer must not resolve the new question");
            Assert.AreEqual(RunKey, second.Receipts.Get(answer.Id).RunId);
            Assert.AreEqual(InboxReceiptKind.Answer, second.Receipts.Get(fresh.Id).Kind);
        }

        [TestMethod]
        public async Task ReplayedRefusedGoal_AfterRestart_IsNotStartedOrRefusedAgain()
        {
            // Arrange — the goal is refused (its working dir is missing), then replayed.
            var goal = Goal("ship the feature");
            var missingDir = Path.Combine(Path.GetTempPath(), $"aqueen-missing-{Guid.NewGuid():N}");
            var first = StartProcess(missingDir, RecordingCommsClient.Poll("c1", goal));
            await first.DrainAsync().ConfigureAwait(false);

            // Act
            var second = StartProcess(RecordingCommsClient.Poll("c1", goal));
            await second.DrainAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(first.Comms.Notifications.Exists(n => n.Text.StartsWith("Could not start a run for:", StringComparison.Ordinal)));
            Assert.AreEqual(0, second.Index.GetAll().Count, "the owner was told it did not start; a replay must not start it");
            Assert.AreEqual(0, second.Comms.Notifications.Count);
        }

        [TestMethod]
        public async Task ConcurrentDuplicateGoal_PastTheReceiptCheck_TheDatabaseStartsOneRun()
        {
            // Arrange — both processes' receipt checks report "not seen", the window where
            // two deliveries pass the check before either commits.
            var goal = Goal("ship the feature");
            var first = StartProcess(RecordingCommsClient.Poll("c1", goal), blindReceiptCheck: true);
            var second = StartProcess(RecordingCommsClient.Poll("c1", goal), blindReceiptCheck: true);

            // Act
            await Task.WhenAll(first.DrainAsync(), second.DrainAsync()).ConfigureAwait(false);

            // Assert
            var run = first.Index.GetAll().Single();
            Assert.AreEqual(run.RunId, first.Receipts.Get(goal.Id).RunId);
            Assert.AreEqual(1, StartAcks(first.Comms) + StartAcks(second.Comms), "only the delivery that started the run acks it");
            Assert.IsFalse(first.Comms.Notifications.Concat(second.Comms.Notifications)
                .Any(n => n.Text.StartsWith("Could not start", StringComparison.Ordinal)), "the losing delivery is silent");
        }

        [TestMethod]
        public async Task ConcurrentDuplicateAnswer_PastTheReceiptCheck_IsAppliedOnce()
        {
            // Arrange
            var answer = Answer("use the staging db");
            var first = StartProcess(RecordingCommsClient.Poll("c1", answer), blindReceiptCheck: true);
            var second = StartProcess(RecordingCommsClient.Poll("c1", answer), blindReceiptCheck: true);

            // Act
            await Task.WhenAll(first.DrainAsync(), second.DrainAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, first.Awaiter.Applied.Count + second.Awaiter.Applied.Count);
        }

        [TestMethod]
        public async Task ReplayedControl_AfterItWasHandled_IsSkipped()
        {
            // Arrange — process 1 starts a run and answers a status control for it. The
            // control names the run explicitly, which Comms does not yet do (short-id
            // follow-up), but it resolves the run without a topic or the restore scan.
            var index = new EfRunIndex(new FileContextFactory(_options), TimeProvider.System);
            var runId = index.Register("ship the feature", Path.GetTempPath(), Channel).RunId;
            var control = new InboundMessage
            {
                RunId = runId,
                Kind = InboundKind.Control,
                Text = "status",
                ChannelId = Channel,
                ReceivedAtUtc = DateTimeOffset.UtcNow,
            };
            var first = StartProcess(RecordingCommsClient.Poll("c1", control));
            await first.BindAsync(runId).ConfigureAwait(false);
            await first.DrainAsync().ConfigureAwait(false);

            // Act — process 2 is handed the same control again.
            var second = StartProcess(RecordingCommsClient.Poll("c1", control));
            await second.DrainAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(first.Comms.Notifications.Exists(n => n.Text.StartsWith($"Run {runId}: Pending", StringComparison.Ordinal)));
            Assert.AreEqual(runId, second.Receipts.Get(control.Id).RunId);
            Assert.AreEqual(InboxReceiptKind.Control, second.Receipts.Get(control.Id).Kind);
            Assert.AreEqual(0, second.Comms.Notifications.Count, "a handled control is not handled again");
        }

        [TestMethod]
        public async Task ReplayedGoal_WhoseBindingFailedAfterTheRunWasSaved_IsReboundOnce_AndRunsOnce()
        {
            // Arrange — process 1 saves the run and its receipt, then binding fails, and the
            // host dies before the executor claims the run.
            var goal = Goal("ship the feature");
            var first = StartProcessWithFailingBinding(RecordingCommsClient.Poll("c1", goal));
            await first.DrainAsync().ConfigureAwait(false);
            var runId = first.Index.GetAll().Single().RunId;
            Assert.IsNull(first.Bindings.Get(runId), "precondition: the run was left unbound");
            Assert.AreEqual(0, StartAcks(first.Comms));

            // Act — process 2 boots (the startup pass re-enqueues the Pending run), is
            // handed the goal again, then executes its queue. Process 3 gets one more replay.
            var second = StartProcess(RecordingCommsClient.Poll("c1", goal));
            await second.StartupAsync().ConfigureAwait(false);
            await second.DrainAsync().ConfigureAwait(false);
            await second.ExecuteQueuedAsync().ConfigureAwait(false);
            var third = StartProcess(RecordingCommsClient.Poll("c1", goal));
            await third.DrainAsync().ConfigureAwait(false);
            await third.ExecuteQueuedAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, second.Index.GetAll().Count, "a re-bind starts no second run");
            var binding = second.Bindings.Get(runId);
            Assert.IsNotNull(binding, "the replay must bind the orphaned run");
            Assert.AreEqual(Channel, binding.ChannelId);
            Assert.AreEqual(1, second.Comms.CreatedTopics.Count);
            Assert.AreEqual(1, StartAcks(second.Comms));
            CollectionAssert.AreEqual(new[] { runId }, second.Dequeued, "the startup pass and the re-bind must not both enqueue it");
            CollectionAssert.AreEqual(new[] { runId }, second.Dispatcher.Executed);
            Assert.AreEqual(RunStatus.Succeeded, second.Index.Get(runId).Status);
            Assert.IsTrue(second.Comms.Notifications.Exists(n => n.Text.Contains("finished: Succeeded", StringComparison.Ordinal)));
            Assert.AreEqual(0, third.Comms.Notifications.Count, "a replay after the re-bind does nothing");
            Assert.AreEqual(0, third.Comms.CreatedTopics.Count);
            Assert.AreEqual(0, third.Dispatcher.Executed.Count);
        }

        [TestMethod]
        public async Task ReplayedGoal_OrphanTheStartupPassDidNotQueue_IsEnqueuedByTheRebind_AndRunsOnce()
        {
            // Arrange
            var goal = Goal("ship the feature");
            var first = StartProcessWithFailingBinding(RecordingCommsClient.Poll("c1", goal));
            await first.DrainAsync().ConfigureAwait(false);
            var runId = first.Index.GetAll().Single().RunId;

            // Act — no startup pass queued the run (its step failed and it stayed Pending);
            // the goal is replayed twice.
            var second = StartProcess(RecordingCommsClient.Poll("c1", goal, goal));
            await second.DrainAsync().ConfigureAwait(false);
            await second.ExecuteQueuedAsync().ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { runId }, second.Dequeued, "the second replay must not queue it again");
            CollectionAssert.AreEqual(new[] { runId }, second.Dispatcher.Executed);
            Assert.AreEqual(1, StartAcks(second.Comms));
        }

        [TestMethod]
        public async Task ReplayedGoal_WhoseRunIsAlreadyQueuedInThisProcess_IsNotEnqueuedAgain()
        {
            // Arrange — the binding failed in this same process; the run is still on its queue.
            var goal = Goal("ship the feature");
            var process = StartProcessWithFailingBinding(RecordingCommsClient.Poll("c1", goal), RecordingCommsClient.Poll("c2", goal));
            await process.DrainAsync().ConfigureAwait(false);

            // Act
            await process.ExecuteQueuedAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, process.Dequeued.Count, "the facade already queued it; the replay must not queue it again");
            Assert.AreEqual(1, process.Dispatcher.Executed.Count);
        }

        // Comms evicts a batch only when the next poll carries its cursor, so after an
        // outage longer than the retention the first batch replays week-old messages. The
        // prune must wait until that batch has been checked against the receipts.
        [TestMethod]
        public async Task HostStart_AfterAnOutageLongerThanTheRetention_PrunesOnlyAfterTheFirstBatch()
        {
            // Arrange
            var clock = new MutableClock(DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
            var goal = Goal("ship the feature");
            var first = StartProcess(clock, RecordingCommsClient.Poll("c1", goal));
            await first.DrainAsync().ConfigureAwait(false);
            clock.Now += TimeSpan.FromDays(8);

            // Act — the host comes back after 8 days and is handed the goal again.
            var second = StartProcess(clock, RecordingCommsClient.Poll("c1", goal));
            await second.RunHostedConsumerAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, second.Index.GetAll().Count, "the replayed goal must not start a second run");
            Assert.IsFalse(second.Receipts.Exists(goal.Id), "the old receipt is pruned once the first batch is handled");
        }

        [TestMethod]
        public async Task ReplayedGoal_WhoseOrphanedRunAlreadyEnded_GetsItsNotice_AndIsNotLeftActive()
        {
            // Arrange
            var goal = Goal("ship the feature");
            var first = StartProcessWithFailingBinding(RecordingCommsClient.Poll("c1", goal));
            await first.DrainAsync().ConfigureAwait(false);
            var runId = first.Index.GetAll().Single().RunId;
            first.Index.MarkStopped(runId, RunInterruption.StoppedReason, RunStopReason.Owner);

            // Act
            var second = StartProcess(RecordingCommsClient.Poll("c1", goal));
            await second.DrainAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(second.Bindings.Get(runId));
            Assert.IsTrue(second.Comms.Notifications.Exists(n => n.Text.Contains("finished: Stopped", StringComparison.Ordinal)));
            CollectionAssert.DoesNotContain(second.Notifier.GetRegisteredRunIds().ToList(), runId, "an ended run is not owner-bound");
        }

        private static InboundMessage Goal(string text) => new()
        {
            RunId = Guid.NewGuid().ToString("N"),
            Kind = InboundKind.Goal,
            Text = text,
            ChannelId = Channel,
            ReceivedAtUtc = DateTimeOffset.UtcNow,
        };

        private static InboundMessage Answer(string text) => new()
        {
            RunId = RunKey,
            Kind = InboundKind.Answer,
            Text = text,
            ChannelId = Channel,
            ReceivedAtUtc = DateTimeOffset.UtcNow,
        };

        private static int StartAcks(RecordingCommsClient comms)
            => comms.Notifications.Count(n => n.Text.StartsWith("Started run", StringComparison.Ordinal));

        private Process StartProcess(params InboxPollResult[] polls)
            => new(_options, new RunStore(_runsRoot), _workingDir, blindReceiptCheck: false, polls);

        private Process StartProcess(string workingDir, params InboxPollResult[] polls)
            => new(_options, new RunStore(_runsRoot), workingDir, blindReceiptCheck: false, polls);

        private Process StartProcess(InboxPollResult poll, bool blindReceiptCheck)
            => new(_options, new RunStore(_runsRoot), _workingDir, blindReceiptCheck, [poll]);

        private Process StartProcessWithFailingBinding(params InboxPollResult[] polls)
            => new(_options, new RunStore(_runsRoot), _workingDir, blindReceiptCheck: false, polls, failBinding: true);

        private Process StartProcess(TimeProvider clock, params InboxPollResult[] polls)
            => new(_options, new RunStore(_runsRoot), _workingDir, blindReceiptCheck: false, polls, clock: clock);

        // One host lifetime over the shared database file: the production run-start path
        // (starter -> facade -> run index) and receipt store, with Comms and the awaiter
        // as doubles.
        private sealed class Process
        {
            private readonly ServiceProvider _provider;

            public Process(DbContextOptions<AQueenContext> options, RunStore runStore, string workingDir, bool blindReceiptCheck, InboxPollResult[] polls, bool failBinding = false, TimeProvider clock = null)
            {
                Comms = new RecordingCommsClient(polls);
                var services = new ServiceCollection();
                services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
                services.AddSingleton(clock ?? TimeProvider.System);
                services.AddSingleton<IDbContextFactory<AQueenContext>>(new FileContextFactory(options));
                services.AddSingleton<IRunIndex, EfRunIndex>();
                services.AddSingleton<EfRunBindingStore>();
                services.AddSingleton<IRunBindingStore>(sp => failBinding
                    ? new FailingBindStore(sp.GetRequiredService<EfRunBindingStore>())
                    : sp.GetRequiredService<EfRunBindingStore>());
                services.AddSingleton<EfInboxReceiptStore>();
                services.AddSingleton<IInboxReceiptStore>(sp => blindReceiptCheck
                    ? new BlindCheckReceiptStore(sp.GetRequiredService<EfInboxReceiptStore>())
                    : sp.GetRequiredService<EfInboxReceiptStore>());
                services.AddSingleton<IProjectStore>(new InMemoryProjectStore(TimeProvider.System));
                services.AddSingleton(runStore);
                services.AddSingleton<RunQueue>();
                services.AddSingleton<IRunTopicMap, RunTopicMap>();
                services.AddSingleton<IRunChannelMap, RunChannelMap>();
                services.AddSingleton<IRunCompletionNotifier, OwnerRunCompletionNotifier>();
                services.AddSingleton<IRunCancellationRegistry, RunCancellationRegistry>();
                services.AddSingleton<IRunInputAwaiter>(Awaiter);
                services.AddSingleton<IWorkingTreeFingerprint>(new FixedFingerprint());
                services.AddSingleton<IRunPauseService, RunPauseService>();
                services.AddSingleton(StubWorkingDirPolicy.Unconfigured);
                services.AddSingleton(Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = Channel, DefaultWorkingDir = workingDir }));
                services.AddScoped<ICommsClient>(_ => Comms);
                services.AddScoped(_ => PhaseRecorders.For(runStore));
                services.AddScoped<IRunFacade, RunFacade>();
                services.AddScoped<IInboxRunStarter, RunFacadeInboxRunStarter>();
                services.AddScoped<IRunChannelBinder, RunChannelBinder>();
                services.AddSingleton<IRunModeDispatcher>(Dispatcher);
                services.AddSingleton(Options.Create(new RunResumptionOptions()));
                services.AddSingleton<RunResumptionService>();
                services.AddSingleton<RunExecutionService>();
                services.AddSingleton<CommsInboxConsumer>();
                _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
            }

            public RecordingCommsClient Comms { get; }

            public AnswerRecordingAwaiter Awaiter { get; } = new();

            public RecordingDispatcher Dispatcher { get; } = new();

            public List<string> Dequeued { get; } = [];

            public IRunIndex Index => _provider.GetRequiredService<IRunIndex>();

            public IInboxReceiptStore Receipts => _provider.GetRequiredService<EfInboxReceiptStore>();

            public IRunBindingStore Bindings => _provider.GetRequiredService<EfRunBindingStore>();

            public IRunTopicMap TopicMap => _provider.GetRequiredService<IRunTopicMap>();

            public IRunCompletionNotifier Notifier => _provider.GetRequiredService<IRunCompletionNotifier>();

            public Task DrainAsync()
                => _provider.GetRequiredService<CommsInboxConsumer>().PollLoopAsync(string.Empty, Comms.DrainToken);

            // The startup resumption pass and its notice drain, run to completion.
            public async Task StartupAsync()
            {
                var resumption = _provider.GetRequiredService<RunResumptionService>();
                await resumption.StartAsync(CancellationToken.None).ConfigureAwait(false);
                await resumption.NoticeDrain.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }

            // The executor: runs every run id on the queue, in order, until it is empty.
            public async Task ExecuteQueuedAsync()
            {
                var queue = _provider.GetRequiredService<RunQueue>();
                var executor = _provider.GetRequiredService<RunExecutionService>();
                while (queue.TryDequeue(out var runId))
                {
                    Dequeued.Add(runId);
                    await executor.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);
                }
            }

            // The consumer as the host runs it (ExecuteAsync), stopped once Comms has served
            // every scripted poll.
            public async Task RunHostedConsumerAsync()
            {
                var consumer = _provider.GetRequiredService<CommsInboxConsumer>();
                var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = Comms.DrainToken.Register(() => drained.TrySetResult());
                await consumer.StartAsync(CancellationToken.None).ConfigureAwait(false);
                await drained.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                await consumer.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }

            public async Task BindAsync(string runId)
            {
                using var scope = _provider.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IRunChannelBinder>()
                    .BindAsync(runId, "ship the feature", Channel, CancellationToken.None)
                    .ConfigureAwait(false);
                Comms.Notifications.Clear();
            }
        }

        // A binding store whose first Bind fails: the host dying, or binding throwing, after
        // the run and its receipt were saved. Later binds succeed.
        private sealed class FailingBindStore(IRunBindingStore inner) : IRunBindingStore
        {
            private int _binds;

            public void Bind(string runId, string channelId)
            {
                if (Interlocked.Increment(ref _binds) == 1)
                {
                    throw new InvalidOperationException("binding failed");
                }

                inner.Bind(runId, channelId);
            }

            public void SetTopic(string runId, int threadId) => inner.SetTopic(runId, threadId);

            public bool MarkCompletionNotified(string runId) => inner.MarkCompletionNotified(runId);

            public void MarkTopicClosed(string runId) => inner.MarkTopicClosed(runId);

            public void MarkPauseNotified(string runId) => inner.MarkPauseNotified(runId);

            public RunBinding Get(string runId) => inner.Get(runId);

            public IReadOnlyList<RunBinding> GetAwaitingCompletionNotice() => inner.GetAwaitingCompletionNotice();
        }

        // A receipt store whose pre-check never sees a receipt, so the only guard left is
        // the database: the run insert's transaction for a goal, TryRecord for an answer.
        private sealed class BlindCheckReceiptStore(IInboxReceiptStore inner) : IInboxReceiptStore
        {
            public bool Exists(Guid messageId) => false;

            public bool TryRecord(Guid messageId, InboxReceiptKind kind, string runId) => inner.TryRecord(messageId, kind, runId);

            public void SetRunId(Guid messageId, string runId) => inner.SetRunId(messageId, runId);

            public InboxReceipt Get(Guid messageId) => inner.Get(messageId);

            public int Prune(TimeSpan retention) => inner.Prune(retention);
        }

        // A run is always parked on a question; records every answer that resolves it.
        private sealed class AnswerRecordingAwaiter : IRunInputAwaiter
        {
            private readonly Lock _gate = new();
            private readonly List<(string RunId, string Answer)> _applied = [];

            public List<(string RunId, string Answer)> Applied
            {
                get
                {
                    lock (_gate)
                    {
                        return [.. _applied];
                    }
                }
            }

            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
                => throw new NotSupportedException("The consumer never awaits; it only resolves.");

            public bool TryResolve(string runId, string answer)
            {
                lock (_gate)
                {
                    _applied.Add((runId, answer));
                }

                return true;
            }

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }

        // Records every run it drives and ends it as a success.
        private sealed class RecordingDispatcher : IRunModeDispatcher
        {
            private readonly Lock _gate = new();
            private readonly List<string> _executed = [];

            public List<string> Executed
            {
                get
                {
                    lock (_gate)
                    {
                        return [.. _executed];
                    }
                }
            }

            public Task<Outcome> DispatchAsync(
                RunMode mode, Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
            {
                lock (_gate)
                {
                    _executed.Add(runId.Value);
                }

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
                    CriticNotes: "ok",
                    FailureHandling: null));
            }
        }

        private sealed class MutableClock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
