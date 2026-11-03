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
    // ADR-0021 phase 1: the run binding survives a host restart. Each "process" is a
    // fresh DI graph (fresh in-memory maps, notifier and Comms double) over the same
    // SQLite file and run tree, so only what was persisted carries across.
    [TestClass]
    public class RunBindingRestartTests
    {
        private const string Channel = "project-a";
        private const string DefaultChannel = "approvals";
        private const int Thread = 4242;

        private readonly MutableClock _clock = new(DateTimeOffset.Parse("2026-10-20T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        private string _dbPath;
        private string _runsRoot;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-binding-{Guid.NewGuid():N}.db");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-binding-runs-{Guid.NewGuid():N}");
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
                Directory.Delete(_runsRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp files.
            }
        }

        [TestMethod]
        public async Task Restart_InTopicControlStatusResolves_AndTheResumedRunsNoticeArrivesOnceInItsTopic()
        {
            // Arrange — process 1 binds a run to its topic, the run starts, then the host dies.
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            first.Index.MarkRunning(runId);
            await WriteJournalAsync(runId).ConfigureAwait(false);

            // Act — process 2: the startup scan, an in-topic /control status, then the
            // executor drives the resumed run to its end. Process 3 is one more restart.
            var second = StartProcess(RecordingCommsClient.Poll("c1", Control("status", Thread)));
            await second.StartupAsync().ConfigureAwait(false);
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);
            await second.Executor.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var third = StartProcess();
            await third.StartupAsync().ConfigureAwait(false);

            // Assert
            var reply = second.Comms.Notifications[0];
            StringAssert.StartsWith(reply.Text, $"Run {runId}: Running", "the in-topic control must resolve to the run after the restart");
            Assert.AreEqual(Thread, reply.MessageThreadId);
            var notice = second.Comms.Notifications.Single(n => n.Text.Contains("finished", StringComparison.Ordinal));
            StringAssert.Contains(notice.Text, "finished: Succeeded");
            Assert.AreEqual(Thread, notice.MessageThreadId, "the completion notice belongs in the run's topic");
            Assert.AreEqual(Channel, notice.ChannelId);
            CollectionAssert.AreEqual(new[] { (Thread, Channel) }, second.Comms.ClosedTopics);
            Assert.AreEqual(0, third.Comms.Notifications.Count, "a later restart must not announce the run again");
            Assert.IsNotNull(third.Bindings.Get(runId).CompletionNotifiedAt);
            Assert.IsNotNull(third.Bindings.Get(runId).TopicClosedAt);
        }

        [TestMethod]
        public async Task HostShutdown_KeepsTheTopicOpenAndTheBinding_ForTheResume()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            first.Index.MarkRunning(runId);
            using var host = new CancellationTokenSource();
            await host.CancelAsync().ConfigureAwait(false);

            // Act
            var rethrow = await first.Executor.HandleRunCancellationAsync(runId, host.Token).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(rethrow, "host shutdown still propagates");
            Assert.IsFalse(first.Comms.Notifications.Exists(n => n.Text.Contains("finished", StringComparison.Ordinal)),
                "an interruption is not a completion");
            Assert.AreEqual(0, first.Comms.ClosedTopics.Count, "the topic stays open for the resumed run");
            Assert.AreEqual(Thread, first.TopicMap.GetThreadId(runId));
            Assert.IsNull(first.Bindings.Get(runId).CompletionNotifiedAt);
            var record = first.Index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreEqual(RunInterruption.InterruptedReason, record.Error);
        }

        [TestMethod]
        public async Task OwnerStop_StillNotifiesAndClosesTheTopic()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            first.Index.MarkRunning(runId);

            // Act
            await first.Executor.HandleRunCancellationAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var notice = first.Comms.Notifications.Single(n => n.Text.Contains("finished", StringComparison.Ordinal));
            StringAssert.Contains(notice.Text, "finished: Stopped");
            CollectionAssert.AreEqual(new[] { (Thread, Channel) }, first.Comms.ClosedTopics);
            Assert.IsNotNull(first.Bindings.Get(runId).CompletionNotifiedAt);
        }

        [TestMethod]
        public async Task Startup_SendsAMissedCompletionNotice_OnlyForARunThatEndedInTheLookback()
        {
            // Arrange — both runs ended but the host died before their notices went out;
            // one ended two days ago.
            var first = StartProcess();
            var old = await first.StartBoundRunAsync(101).ConfigureAwait(false);
            var recent = await first.StartBoundRunAsync(102).ConfigureAwait(false);
            first.Index.MarkRunning(old);
            var now = _clock.Now;
            _clock.Now = now - TimeSpan.FromDays(2);
            first.Index.Complete(old, OutcomeFor(old));
            _clock.Now = now;
            first.Index.MarkRunning(recent);
            first.Index.Complete(recent, OutcomeFor(recent));

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);

            // Assert
            var notice = second.Comms.Notifications.Single();
            StringAssert.Contains(notice.Text, "finished: Succeeded - ok");
            Assert.AreEqual(102, notice.MessageThreadId, "only the recent run is announced, in its own topic");
            CollectionAssert.AreEqual(new[] { (102, Channel) }, second.Comms.ClosedTopics);
            Assert.IsNotNull(second.Bindings.Get(recent).CompletionNotifiedAt);
            Assert.IsNull(second.Bindings.Get(old).CompletionNotifiedAt, "an old run is not re-announced");
        }

        [TestMethod]
        public async Task Startup_InterruptedRunThatCannotResume_GetsItsNoticeAndItsTopicClosed()
        {
            // Arrange — interrupted by a shutdown before it wrote a journal.
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            first.Index.MarkRunning(runId);
            first.Index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);

            // Assert
            var notice = second.Comms.Notifications.Single();
            StringAssert.Contains(notice.Text, $"finished: {RunInterruption.NotResumableReason}");
            Assert.AreEqual(Thread, notice.MessageThreadId);
            CollectionAssert.AreEqual(new[] { (Thread, Channel) }, second.Comms.ClosedTopics);
        }

        [TestMethod]
        public async Task Restart_StalePendingRun_IsNotRestored_AndAnOutOfTopicStopResolvesTheNewRun()
        {
            // Arrange — a bound run still Pending when the host stopped, queued three days
            // ago (AB#838: past the re-enqueue window); nothing re-drives it.
            var first = StartProcess();
            var stale = await RegisterAtAsync(first, TimeSpan.FromDays(3), 101).ConfigureAwait(false);
            var second = StartProcess(RecordingCommsClient.Poll("c1", Control("stop", threadId: null)));
            await second.StartupAsync().ConfigureAwait(false);
            var fresh = await second.StartBoundRunAsync(102).ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            CollectionAssert.DoesNotContain(second.Notifier.GetRegisteredRunIds().ToList(), stale);
            Assert.IsNull(second.TopicMap.GetThreadId(stale));
            Assert.IsTrue(second.Comms.Notifications.Exists(n => n.Text == $"Run {fresh} stopped."),
                "the single-active fallback must pick the one run that can make progress");
        }

        // AB#838: a run queued an hour before the host stopped is re-enqueued with its
        // binding restored before the executor starts, and then runs to its end.
        [TestMethod]
        public async Task Restart_RecentPendingRun_IsRestoredAndExecuted_AndItsNoticeArrivesInItsTopic()
        {
            // Arrange
            var first = StartProcess();
            var runId = await RegisterAtAsync(first, TimeSpan.FromHours(1), Thread).ConfigureAwait(false);

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);
            var restoredThread = second.TopicMap.GetThreadId(runId);
            var enqueued = await second.DrainQueueAsync().ConfigureAwait(false);
            foreach (var id in enqueued)
            {
                await second.Executor.ExecuteRunAsync(id, CancellationToken.None).ConfigureAwait(false);
            }

            // Assert
            CollectionAssert.AreEqual(new[] { runId }, enqueued);
            Assert.AreEqual(Thread, restoredThread, "the binding is restored before the executor drives the run");
            Assert.AreEqual(RunStatus.Succeeded, second.Index.Get(runId).Status);
            var notice = second.Comms.Notifications.Single(n => n.Text.Contains("finished", StringComparison.Ordinal));
            StringAssert.Contains(notice.Text, "finished: Succeeded");
            Assert.AreEqual(Thread, notice.MessageThreadId);
            Assert.AreEqual(Channel, notice.ChannelId);
        }

        // AB#838: a run queued three days before the host stopped is closed, not run, and
        // its owner is told why through the background notice drain.
        [TestMethod]
        public async Task Restart_StalePendingRun_IsFailedNotEnqueued_AndItsOwnerIsNotified()
        {
            // Arrange
            var first = StartProcess();
            var runId = await RegisterAtAsync(first, TimeSpan.FromDays(3), Thread).ConfigureAwait(false);

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);
            var enqueued = await second.DrainQueueAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, enqueued.Count);
            var record = second.Index.Get(runId);
            Assert.AreEqual(RunStatus.Failed, record.Status);
            Assert.AreEqual(RunInterruption.StalePendingReason, record.Error);
            var notice = second.Comms.Notifications.Single();
            StringAssert.Contains(notice.Text, $"finished: Failed - {RunInterruption.StalePendingReason}");
            Assert.AreEqual(Thread, notice.MessageThreadId);
            CollectionAssert.AreEqual(new[] { (Thread, Channel) }, second.Comms.ClosedTopics);
            Assert.IsNotNull(second.Bindings.Get(runId).CompletionNotifiedAt);
            CollectionAssert.DoesNotContain(second.Notifier.GetRegisteredRunIds().ToList(), runId);
        }

        // AB#838: a re-enqueued Pending run is the one active run after the restart, so an
        // out-of-topic /control stop resolves to it through the single-active fallback.
        [TestMethod]
        public async Task Restart_RecentPendingRun_IsTheSingleActiveRun_ForAnOutOfTopicStop()
        {
            // Arrange
            var first = StartProcess();
            var recent = await RegisterAtAsync(first, TimeSpan.FromHours(1), 101).ConfigureAwait(false);
            await RegisterAtAsync(first, TimeSpan.FromDays(3), 102).ConfigureAwait(false);
            var second = StartProcess(RecordingCommsClient.Poll("c1", Control("stop", threadId: null)));
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { recent }, second.Notifier.GetRegisteredRunIds().ToList());
            Assert.IsTrue(second.Comms.Notifications.Exists(n => n.Text == $"Run {recent} stopped."),
                "the single-active fallback must pick the re-enqueued run");
        }

        // AB#838: boot 2 fails the stale run but dies before its notice goes out (Comms
        // hangs); boot 3 does neither again. Each boot enqueues the recent run once, the
        // stale run never, and the owner hears about the stale run exactly once.
        [TestMethod]
        public async Task Restart_DoubleBoot_RequeuesTheRecentRunOncePerBoot_AndClosesTheStaleRunOnce()
        {
            // Arrange
            var first = StartProcess();
            var recent = await RegisterAtAsync(first, TimeSpan.FromHours(1), 101).ConfigureAwait(false);
            var stale = await RegisterAtAsync(first, TimeSpan.FromDays(3), 102).ConfigureAwait(false);
            var second = StartProcess();
            second.Comms.HangNotify = true;
            second.Resumption.NoticeTimeout = TimeSpan.FromMilliseconds(100);
            second.Resumption.NoticeDrainCap = TimeSpan.FromMilliseconds(150);

            // Act
            await second.StartupAsync().ConfigureAwait(false);
            var secondEnqueued = await second.DrainQueueAsync().ConfigureAwait(false);
            var failedAt = second.Index.Get(stale).CompletedAt;
            var third = StartProcess();
            await third.StartupAsync().ConfigureAwait(false);
            var thirdEnqueued = await third.DrainQueueAsync().ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { recent }, secondEnqueued);
            CollectionAssert.AreEqual(new[] { recent }, thirdEnqueued);
            Assert.AreEqual(RunStatus.Pending, third.Index.Get(recent).Status);
            Assert.AreEqual(RunStatus.Failed, third.Index.Get(stale).Status);
            Assert.AreEqual(RunInterruption.StalePendingReason, third.Index.Get(stale).Error);
            Assert.AreEqual(failedAt, third.Index.Get(stale).CompletedAt, "the stale run is not closed a second time");
            Assert.AreEqual(0, second.Comms.Notifications.Count);
            var notice = third.Comms.Notifications.Single();
            StringAssert.Contains(notice.Text, $"finished: Failed - {RunInterruption.StalePendingReason}");
            Assert.AreEqual(102, notice.MessageThreadId);
            Assert.IsNotNull(third.Bindings.Get(stale).CompletionNotifiedAt);
            Assert.IsNull(third.Bindings.Get(recent).CompletionNotifiedAt);
        }

        [TestMethod]
        public async Task Restart_OldInterruptedRunOutsideTheLookback_IsNeitherRestoredNorAnnounced()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            first.Index.MarkRunning(runId);
            var now = _clock.Now;
            _clock.Now = now - TimeSpan.FromDays(2);
            first.Index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);
            _clock.Now = now;

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);

            // Assert
            CollectionAssert.DoesNotContain(second.Notifier.GetRegisteredRunIds().ToList(), runId);
            Assert.IsNull(second.TopicMap.GetThreadId(runId));
            Assert.AreEqual(0, second.Comms.Notifications.Count);
        }

        [TestMethod]
        public async Task Startup_WithCommsHung_ReturnsPromptly_AndSendsTheMissedNoticesInTheBackground()
        {
            // Arrange — three runs ended without their notices; Comms now hangs on every send.
            var first = StartProcess();
            var runIds = new List<string>();
            for (var thread = 101; thread <= 103; thread++)
            {
                var runId = await first.StartBoundRunAsync(thread).ConfigureAwait(false);
                first.Index.MarkRunning(runId);
                first.Index.Complete(runId, OutcomeFor(runId));
                runIds.Add(runId);
            }

            var second = StartProcess();
            second.Comms.HangNotify = true;
            var started = System.Diagnostics.Stopwatch.StartNew();

            // Act
            await second.Resumption.StartAsync(CancellationToken.None).ConfigureAwait(false);
            started.Stop();
            var drainRunning = !second.Resumption.NoticeDrain.IsCompleted;
            await second.Resumption.StopAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(5), $"StartAsync took {started.Elapsed}");
            Assert.IsTrue(drainRunning, "the notices are sent after StartAsync returns");
            Assert.IsTrue(second.Resumption.NoticeDrain.IsCompleted, "StopAsync ends the drain");
            Assert.IsTrue(runIds.TrueForAll(id => second.Bindings.Get(id).CompletionNotifiedAt is null),
                "an undelivered notice is left for the next boot");
        }

        [TestMethod]
        public async Task NoticeDrain_StopsAtItsTotalCap_AndLeavesTheRestForTheNextBoot()
        {
            // Arrange
            var first = StartProcess();
            var runIds = new List<string>();
            for (var thread = 101; thread <= 103; thread++)
            {
                var runId = await first.StartBoundRunAsync(thread).ConfigureAwait(false);
                first.Index.MarkRunning(runId);
                first.Index.Complete(runId, OutcomeFor(runId));
                runIds.Add(runId);
            }

            var second = StartProcess();
            second.Comms.HangNotify = true;
            second.Resumption.NoticeTimeout = TimeSpan.FromMilliseconds(100);
            second.Resumption.NoticeDrainCap = TimeSpan.FromMilliseconds(150);

            // Act
            await second.Resumption.StartAsync(CancellationToken.None).ConfigureAwait(false);
            await second.Resumption.NoticeDrain.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, second.Comms.Notifications.Count);
            Assert.IsTrue(runIds.TrueForAll(id => second.Bindings.Get(id).CompletionNotifiedAt is null));
        }

        [TestMethod]
        public async Task Bind_NonForumThreadZero_IsStoredAsNoTopic()
        {
            // Arrange
            var first = StartProcess();

            // Act
            var runId = await first.StartBoundRunAsync(0).ConfigureAwait(false);

            // Assert
            Assert.IsNull(first.Bindings.Get(runId).ThreadId);
            Assert.IsNull(first.TopicMap.GetThreadId(runId));
        }

        [TestMethod]
        public async Task Bind_BlankChannel_StoresTheDefaultChannelExplicitly()
        {
            // Arrange
            var first = StartProcess();

            // Act
            var runId = await first.StartBoundRunAsync(Thread, channelId: null).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(DefaultChannel, first.Bindings.Get(runId).ChannelId);
            Assert.IsNull(first.Index.Get(runId).ChannelId, "the run row still records what the caller named");
        }

        private Process StartProcess(params InboxPollResult[] polls)
            => new(_options, new RunStore(_runsRoot), _clock, polls);

        // A bound run registered `age` before now; the clock is put back afterwards.
        private async Task<string> RegisterAtAsync(Process process, TimeSpan age, int threadId)
        {
            var now = _clock.Now;
            _clock.Now = now - age;
            try
            {
                return await process.StartBoundRunAsync(threadId).ConfigureAwait(false);
            }
            finally
            {
                _clock.Now = now;
            }
        }

        private async Task WriteJournalAsync(string runId)
        {
            var dir = new RunStore(_runsRoot).RunDirectory(Ulid.Parse(runId));
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "journal.jsonl"), "{}\n").ConfigureAwait(false);
        }

        private static InboundMessage Control(string text, int? threadId) => new()
        {
            RunId = threadId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? Guid.NewGuid().ToString("N"),
            Kind = InboundKind.Control,
            Text = text,
            MessageThreadId = threadId,
            ChannelId = Channel,
            ReceivedAtUtc = DateTimeOffset.UtcNow,
        };

        private static Outcome OutcomeFor(string runId) => new(
            RunId: Ulid.Parse(runId),
            ContractId: Ulid.New(),
            TaskId: Ulid.New(),
            Result: OutcomeResult.Success,
            TotalSteps: 0,
            TotalDurationMs: 0,
            TotalUsage: null,
            SuccessCriteria: [],
            CriticVerdict: CriticVerdict.Pass,
            CriticNotes: "ok",
            FailureHandling: null);

        // One host lifetime: the production singletons over the shared database file and
        // run tree, with Comms and the facade as doubles.
        private sealed class Process
        {
            private readonly ServiceProvider _provider;

            public Process(DbContextOptions<AQueenContext> options, RunStore runStore, TimeProvider clock, InboxPollResult[] polls)
            {
                Comms = new RecordingCommsClient(polls);
                var services = new ServiceCollection();
                services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
                services.AddSingleton(clock);
                services.AddSingleton<IDbContextFactory<AQueenContext>>(new FileContextFactory(options));
                services.AddSingleton<IRunIndex, EfRunIndex>();
                services.AddSingleton<IRunBindingStore, EfRunBindingStore>();
                services.AddSingleton<IInboxReceiptStore, EfInboxReceiptStore>();
                services.AddSingleton(runStore);
                services.AddSingleton<RunQueue>();
                services.AddSingleton<IRunTopicMap, RunTopicMap>();
                services.AddSingleton<IRunChannelMap, RunChannelMap>();
                services.AddSingleton<IRunCompletionNotifier, OwnerRunCompletionNotifier>();
                services.AddSingleton<IRunCancellationRegistry, RunCancellationRegistry>();
                services.AddSingleton<IProjectStore>(new InMemoryProjectStore(TimeProvider.System));
                services.AddSingleton<IWorkingTreeFingerprint>(new FixedFingerprint());
                services.AddSingleton<IRunPauseService, RunPauseService>();
                services.AddSingleton<IRunModeDispatcher, SucceedingDispatcher>();
                services.AddSingleton(StubWorkingDirPolicy.Unconfigured);
                services.AddSingleton(Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = DefaultChannel }));
                services.AddSingleton(Options.Create(new RunResumptionOptions()));
                services.AddScoped<ICommsClient>(_ => Comms);
                services.AddScoped<IRunFacade>(_ => Facade);
                services.AddScoped<IRunChannelBinder, RunChannelBinder>();
                services.AddScoped(_ => PhaseRecorders.For(runStore));
                services.AddSingleton<RunResumptionService>();
                services.AddSingleton<RunExecutionService>();
                services.AddSingleton<CommsInboxConsumer>();
                _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
            }

            public RecordingCommsClient Comms { get; }

            public TelegramStubRunFacade Facade { get; } = new();

            public IRunIndex Index => _provider.GetRequiredService<IRunIndex>();

            public IRunBindingStore Bindings => _provider.GetRequiredService<IRunBindingStore>();

            public IRunTopicMap TopicMap => _provider.GetRequiredService<IRunTopicMap>();

            public RunExecutionService Executor => _provider.GetRequiredService<RunExecutionService>();

            public CommsInboxConsumer Consumer => _provider.GetRequiredService<CommsInboxConsumer>();

            public IRunCompletionNotifier Notifier => _provider.GetRequiredService<IRunCompletionNotifier>();

            public RunResumptionService Resumption => _provider.GetRequiredService<RunResumptionService>();

            // Every run id this process's startup put on its queue, in queue order. The
            // queue never completes, so the read ends on a short timeout.
            public async Task<List<string>> DrainQueueAsync()
            {
                var queue = _provider.GetRequiredService<RunQueue>();
                var result = new List<string>();
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                try
                {
                    await foreach (var id in queue.DequeueAllAsync(cts.Token).ConfigureAwait(false))
                    {
                        result.Add(id);
                    }
                }
                catch (OperationCanceledException)
                {
                }

                return result;
            }

            // The startup scan plus its background notice drain, run to completion.
            public async Task StartupAsync()
            {
                await Resumption.StartAsync(CancellationToken.None).ConfigureAwait(false);
                await Resumption.NoticeDrain.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }

            public async Task<string> StartBoundRunAsync(int threadId, string channelId = Channel)
            {
                var runId = Index.Register("ship the feature", Path.GetTempPath(), channelId).RunId;
                Facade.SeedGoal(runId, "ship the feature");
                Comms.FixedThreadId = threadId;
                using var scope = _provider.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IRunChannelBinder>()
                    .BindAsync(runId, "ship the feature", channelId, CancellationToken.None)
                    .ConfigureAwait(false);
                return runId;
            }
        }

        private sealed class SucceedingDispatcher : IRunModeDispatcher
        {
            public Task<Outcome> DispatchAsync(
                RunMode mode, Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
                => Task.FromResult(OutcomeFor(runId.Value));
        }

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }

        private sealed class MutableClock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
