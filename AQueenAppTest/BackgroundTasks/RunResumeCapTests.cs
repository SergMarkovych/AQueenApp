using AQueen.App.BackgroundTasks;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types.Configurations;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#882: every resume of a run is counted in the run index (the trusted store), and a run
    // resumed more than RunResumption:MaxResumes times fails with a plain reason instead of
    // being driven again. A kill during a step cuts the journal back and the replay makes that
    // step's model call again, uncounted; the cap bounds how many times that can happen.
    [TestClass]
    public class RunResumeCapTests
    {
        private const int DefaultMaxResumes = 5;
        private const int PausedStep = 3;

        private string _dbPath;
        private string _runsRoot;
        private RunStore _store;
        private EfRunIndex _index;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-resume-cap-{Guid.NewGuid():N}.db");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-resume-cap-runs-{Guid.NewGuid():N}");
            _store = SignedRunStores.Create(_runsRoot);
            var options = new DbContextOptionsBuilder<AQueenContext>().UseSqlite($"Data Source={_dbPath}").Options;
            using (var context = new AQueenContext(options))
            {
                context.Database.Migrate();
            }

            _index = new EfRunIndex(new FileContextFactory(options), TimeProvider.System);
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
        public async Task Startup_ARunningRunRestartedMoreThanTheDefaultCap_FailsWithTheReason_AndIsNotQueued()
        {
            // Arrange — a run killed mid-step on every boot: it is still Running each time.
            var runId = await SeedRunningAsync().ConfigureAwait(false);

            // Act — MaxResumes boots resume it; the next one must not.
            for (var boot = 1; boot <= DefaultMaxResumes; boot++)
            {
                var queue = new RunQueue();
                await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
                CollectionAssert.AreEqual(new[] { runId }, await DrainAsync(queue).ConfigureAwait(false), $"boot {boot} is within the cap");
            }

            var lastQueue = new RunQueue();
            await Build(lastQueue).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, (await DrainAsync(lastQueue).ConfigureAwait(false)).Count, "a run past the cap is never queued");
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Failed, record.Status);
            Assert.AreEqual("The run was restarted too many times (5); stopped to protect the budget.", record.Error);
        }

        [TestMethod]
        public async Task Startup_AnInterruptedRunRestartedMoreThanTheDefaultCap_FailsWithTheReason()
        {
            // Arrange — a run the host stopped as Interrupted on every graceful shutdown. Counted:
            // run code runs as the host's user, so it can stop the host as easily as kill it.
            var runId = await SeedRunningAsync().ConfigureAwait(false);
            Assert.IsTrue(_index.MarkStopped(runId, RunInterruption.InterruptedReason, AQueen.Types.Enums.RunStopReason.HostRestart, RunStatus.Running));

            // Act
            for (var boot = 1; boot <= DefaultMaxResumes; boot++)
            {
                var queue = new RunQueue();
                await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
                CollectionAssert.AreEqual(new[] { runId }, await DrainAsync(queue).ConfigureAwait(false), $"boot {boot} is within the cap");
            }

            var lastQueue = new RunQueue();
            await Build(lastQueue).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, (await DrainAsync(lastQueue).ConfigureAwait(false)).Count);
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Failed, record.Status, "an interrupted run past the cap is failed, not left Stopped");
            Assert.AreEqual("The run was restarted too many times (5); stopped to protect the budget.", record.Error);
            Assert.IsNotNull(record.CompletedAt, "the failure gets an end time, so the startup drain sends its notice");
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Startup_ResumingARunningOrInterruptedRun_CountsOneResumeBeforeItIsQueued(bool interrupted)
        {
            // Arrange
            var runId = await SeedRunningAsync().ConfigureAwait(false);
            if (interrupted)
            {
                Assert.IsTrue(_index.MarkStopped(runId, RunInterruption.InterruptedReason, AQueen.Types.Enums.RunStopReason.HostRestart, RunStatus.Running));
            }

            var queue = new RunQueue();

            // Act
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { runId }, await DrainAsync(queue).ConfigureAwait(false));
            Assert.AreEqual(1, _index.Get(runId).ResumeCount);
        }

        [TestMethod]
        public async Task Startup_RequeuingAPendingRunResumedFromAPause_CountsNoResume()
        {
            // Arrange — the owner's answer moved it to Pending; the host died before it was claimed.
            var runId = await SeedPausedAsync(answered: true).ConfigureAwait(false);
            Assert.IsTrue(_index.ResumePaused(runId));
            var queue = new RunQueue();

            // Act
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { runId }, await DrainAsync(queue).ConfigureAwait(false));
            Assert.AreEqual(0, _index.Get(runId).ResumeCount, "no step ran since it was queued");
        }

        [TestMethod]
        public async Task Startup_RequeuingAFreshPendingRun_CountsNoResume()
        {
            // Arrange — queued and never claimed: it never ran, so re-queuing it resumes nothing.
            var runId = _index.Register("goal", workingDir: string.Empty).RunId;
            var queue = new RunQueue();

            // Act
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { runId }, await DrainAsync(queue).ConfigureAwait(false));
            Assert.AreEqual(0, _index.Get(runId).ResumeCount);
        }

        // A Pending row was never claimed since the owner's answer: no step ran, so a restart
        // cannot have cut a model call, and re-queuing it is not counted however often it happens.
        [TestMethod]
        public async Task Startup_APendingRunResumedFromAPause_RequeuedPastTheCap_IsNeverFailed()
        {
            // Arrange
            var runId = await SeedPausedAsync(answered: true).ConfigureAwait(false);
            Assert.IsTrue(_index.ResumePaused(runId));

            // Act — one more boot than the default cap.
            for (var boot = 1; boot <= DefaultMaxResumes + 1; boot++)
            {
                var queue = new RunQueue();
                await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
                CollectionAssert.AreEqual(new[] { runId }, await DrainAsync(queue).ConfigureAwait(false), $"boot {boot} re-queues it");
            }

            // Assert
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Pending, record.Status);
            Assert.AreEqual(0, record.ResumeCount);
        }

        [TestMethod]
        public async Task Startup_FinishingAResumeWhoseAnswerWasJournaled_CountsOneResume()
        {
            // Arrange — the host died between the answer's journal write and the status write.
            var runId = await SeedPausedAsync(answered: true).ConfigureAwait(false);
            var queue = new RunQueue();

            // Act
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { runId }, await DrainAsync(queue).ConfigureAwait(false));
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Pending, record.Status);
            Assert.AreEqual(1, record.ResumeCount);
        }

        [TestMethod]
        public async Task Startup_FinishingAResumeWhoseAnswerWasJournaled_PastTheCap_FailsWithTheReason_AndIsNotQueued()
        {
            // Arrange
            var runId = await SeedPausedAsync(answered: true).ConfigureAwait(false);
            Assert.IsTrue(_index.TryCountResume(runId, 1));
            var queue = new RunQueue();

            // Act
            await Build(queue, MaxResumes(1)).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, (await DrainAsync(queue).ConfigureAwait(false)).Count);
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Failed, record.Status);
            Assert.AreEqual(RunInterruption.ResumeLimitReason(1), record.Error);
        }

        [TestMethod]
        public async Task OwnerAnswer_ResumingAPausedRun_CountsNoResume()
        {
            // Arrange
            var runId = await SeedPausedAsync(answered: false).ConfigureAwait(false);
            var queue = new RunQueue();
            var pauses = PauseServices.For(_index, _store, queue);

            // Act
            var result = await pauses.ResumeAsync(runId, "SQLite", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.Resumed, result.Status);
            CollectionAssert.AreEqual(new[] { runId }, await DrainAsync(queue).ConfigureAwait(false));
            Assert.AreEqual(0, _index.Get(runId).ResumeCount, "an owner's answer is not a restart");
        }

        [TestMethod]
        public async Task OwnerAnswer_ARunWhoseRestartsReachedTheCap_StillResumes()
        {
            // Arrange — restarts used up the cap; the owner's answer is not one of them.
            var runId = await SeedPausedAsync(answered: false).ConfigureAwait(false);
            Assert.IsTrue(_index.TryCountResume(runId, 1));
            var queue = new RunQueue();
            var pauses = PauseServices.For(_index, _store, queue, resumption: MaxResumes(1));

            // Act
            var result = await pauses.ResumeAsync(runId, "SQLite", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.Resumed, result.Status);
            CollectionAssert.AreEqual(new[] { runId }, await DrainAsync(queue).ConfigureAwait(false));
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Pending, record.Status);
            Assert.AreEqual(1, record.ResumeCount);
        }

        // Each answer needs the owner, so run code cannot drive this loop; only restarts count.
        [TestMethod]
        public async Task OwnerAnswer_APausedRunAnsweredSevenTimesWithoutARestart_NeverFails()
        {
            // Arrange
            var runId = await SeedPausedAsync(answered: false).ConfigureAwait(false);
            var queue = new RunQueue();
            var pauses = PauseServices.For(_index, _store, queue);

            // Act — pause, answer, claim, pause again on the next step.
            for (var answer = 1; answer <= 7; answer++)
            {
                var result = await pauses.ResumeAsync(runId, $"answer {answer}", CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(RunResumeStatus.Resumed, result.Status, $"answer {answer} resumes the run");
                Assert.IsTrue(_index.MarkRunning(runId));
                var now = DateTimeOffset.UtcNow;
                Assert.IsTrue(_index.MarkPaused(runId, new RunPause(PausedStep + answer, "next?", now, now.AddDays(7), new FixedFingerprint().Value)));
            }

            // Assert
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Paused, record.Status);
            Assert.AreEqual(0, record.ResumeCount, "an owner's answer is not a restart");
            Assert.AreEqual(7, (await DrainAsync(queue).ConfigureAwait(false)).Count);
        }

        private static RunResumptionOptions MaxResumes(int max) => new() { MaxResumes = max };

        private RunResumptionService Build(RunQueue queue, RunResumptionOptions resumption = null)
            => new(
                _index,
                _store,
                queue,
                new RunChannelMap(),
                new RunTopicMap(),
                new InMemoryRunBindingStore(TimeProvider.System),
                CompletionNotifiers.None,
                PauseServices.For(_index, _store, queue, resumption: resumption),
                PhaseRecorders.ScopesFor(_store),
                Options.Create(new InboxConsumerOptions()),
                Options.Create(resumption ?? new RunResumptionOptions()),
                TimeProvider.System,
                NullLogger<RunResumptionService>.Instance);

        private async Task<string> SeedRunningAsync()
        {
            var runId = _index.Register("goal", workingDir: string.Empty).RunId;
            Assert.IsTrue(_index.MarkRunning(runId));
            await _store.AppendActivityAsync(
                new ActivityJournalEntry(Ulid.Parse(runId), 0, "baseline", "{}", DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            return runId;
        }

        // A run paused at PausedStep on the fingerprint PauseServices' FixedFingerprint reports,
        // so the tree reads unchanged; answered journals the owner's answer to that step.
        private async Task<string> SeedPausedAsync(bool answered)
        {
            var runId = await SeedRunningAsync().ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            Assert.IsTrue(_index.MarkPaused(runId, new RunPause(PausedStep, "Postgres or SQLite?", now, now.AddDays(7), new FixedFingerprint().Value)));
            if (answered)
            {
                await _store.AppendActivityAsync(
                    new ActivityJournalEntry(Ulid.Parse(runId), PausedStep, IdeAnt.AskOwnerKind, "\"SQLite\"", now), CancellationToken.None).ConfigureAwait(false);
            }

            return runId;
        }

        // The scan enqueues before it returns; the unbounded channel never completes, so the
        // drain ends on a short timeout once the buffered ids are read.
        private static async Task<List<string>> DrainAsync(RunQueue queue)
        {
            var result = new List<string>();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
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

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
