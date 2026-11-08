using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Exceptions;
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
    // ADR-0021 phase 3: a timed-out owner question pauses the run instead of ending it,
    // and the owner's answer (in the run's topic, or the web UI) resumes it through the
    // journal. Each "process" is a fresh DI graph over the same SQLite file and run tree,
    // with the real executor, startup scan, consumer, facade and pause service; only the
    // orchestrator (a scripted dispatcher), Comms and the working-tree fingerprint are doubles.
    [TestClass]
    public class PausedRunResumeTests
    {
        private const string Channel = "project-a";
        private const string DefaultChannel = "approvals";
        private const int Thread = 4242;
        private const int PausedStep = 3;
        private const string Question = "Postgres or SQLite?";

        private readonly MutableClock _clock = new(DateTimeOffset.Parse("2026-10-21T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        private readonly FixedFingerprint _tree = new("tree-at-pause");
        private readonly ScriptedDispatcher _dispatcher = new();
        private readonly InMemoryProjectStore _projects = new(TimeProvider.System);
        private string _dbPath;
        private string _runsRoot;
        private string _workDir;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-pause-{Guid.NewGuid():N}.db");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-pause-runs-{Guid.NewGuid():N}");
            // AB#879: a resume clears bin/ and obj/ under the run's working dir, so each test
            // gets its own (never the shared temp directory).
            _workDir = Path.Combine(Path.GetTempPath(), $"aqueen-pause-work-{Guid.NewGuid():N}");
            DotNetFolders.Seed(Directory.CreateDirectory(_workDir).FullName);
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
                Directory.Delete(_workDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp files.
            }
        }

        [TestMethod]
        public async Task TimedOutQuestion_PausesTheRun_WithNoEnd_AndTheOwnerIsToldInTheOpenTopic()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));

            // Act
            await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            var record = host.Index.Get(runId);
            Assert.AreEqual(RunStatus.Paused, record.Status);
            Assert.IsNull(record.Outcome, "a pause records no outcome");
            Assert.IsNull(record.CompletedAt, "a pause is not an end");
            Assert.AreEqual(new RunPause(PausedStep, Question, _clock.Now, _clock.Now + RunPause.DefaultTtl, "tree-at-pause"), record.Pause);
            var notice = host.Comms.Notifications.Single();
            StringAssert.StartsWith(notice.Text, $"Run {RunText.ShortId(runId)} paused, waiting for your answer: {Question}");
            Assert.AreEqual(Thread, notice.MessageThreadId, "the pause notice goes into the run's topic");
            Assert.AreEqual(0, host.Comms.ClosedTopics.Count, "the topic stays open for the answer");
            CollectionAssert.Contains(host.Notifier.GetRegisteredRunIds().ToList(), runId, "a paused run is still the owner's active run");
            Assert.IsNull(host.Bindings.Get(runId).CompletionNotifiedAt);
        }

        [TestMethod]
        public async Task Restart_PausedRunIsNotRequeued_ThenAnInTopicAnswerResumesIt_AndItFinishesInItsTopic()
        {
            // Arrange — process 1 pauses the run, then the host restarts.
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            var second = StartProcess(RecordingCommsClient.Poll("c1", Answer("use SQLite", Thread)));

            // Act
            await second.StartupAsync().ConfigureAwait(false);
            var queuedAtStartup = second.TryDequeue(out _);
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);
            var resumedDrive = await second.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.IsFalse(queuedAtStartup, "a paused run is not re-enqueued at startup (it would only park again)");
            Assert.AreEqual(runId, resumedDrive, "the answer put the run back on the queue");
            var answer = (await ReadJournalAsync(runId).ConfigureAwait(false))
                .Single(e => e.StepNumber == PausedStep && e.Kind == IdeAnt.AskOwnerKind);
            Assert.AreEqual("\"use SQLite\"", answer.ResultJson, "the answer is journaled as the paused step's ask_owner result");
            Assert.AreEqual(RunStatus.Succeeded, second.Index.Get(runId).Status);
            var reply = second.Comms.Notifications.Single(n => n.Text.StartsWith("Resuming", StringComparison.Ordinal));
            Assert.AreEqual(Thread, reply.MessageThreadId);
            var notice = second.Comms.Notifications.Single(n => n.Text.Contains("finished", StringComparison.Ordinal));
            StringAssert.Contains(notice.Text, "finished: Succeeded");
            Assert.AreEqual(Thread, notice.MessageThreadId, "the run finishes in the same topic");
            CollectionAssert.AreEqual(new[] { (Thread, Channel) }, second.Comms.ClosedTopics);
        }

        [TestMethod]
        public async Task TwoPauseResumeCycles_InOneBoot_AreEachEnqueuedAndDriven()
        {
            // Arrange — the run pauses, resumes, pauses again on a later step, resumes again.
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            _dispatcher.Enqueue(Pause(PausedStep + 2));
            await host.DriveNextAsync().ConfigureAwait(false);

            // Act
            var firstResume = await host.Facade.AnswerAsync(runId, "first answer").ConfigureAwait(false);
            var firstDrive = await host.DriveNextAsync().ConfigureAwait(false);
            var pausedAgain = host.Index.Get(runId);
            var secondResume = await host.Facade.AnswerAsync(runId, "second answer").ConfigureAwait(false);
            var secondDrive = await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(firstResume.IsSuccess);
            Assert.AreEqual(runId, firstDrive, "the first resume must be queued");
            Assert.AreEqual(RunStatus.Paused, pausedAgain.Status);
            Assert.AreEqual(PausedStep + 2, pausedAgain.Pause.Step);
            Assert.IsTrue(secondResume.IsSuccess);
            Assert.AreEqual(runId, secondDrive, "a second resume in the same boot must be queued too");
            Assert.AreEqual(3, _dispatcher.Drives, "start, first resume, second resume");
            Assert.AreEqual(RunStatus.Succeeded, host.Index.Get(runId).Status);
            var answers = (await ReadJournalAsync(runId).ConfigureAwait(false))
                .Where(e => e.Kind == IdeAnt.AskOwnerKind)
                .Select(e => (e.StepNumber, e.ResultJson))
                .ToList();
            CollectionAssert.AreEqual(
                new[] { (PausedStep, "\"first answer\""), (PausedStep + 2, "\"second answer\"") },
                answers);
        }

        [TestMethod]
        public async Task AnswerAfterTheWorkingTreeChanged_IsRefusedInTheTopic_AndTheRunStaysPaused()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            _tree.Value = "tree-after-a-commit";
            var second = StartProcess(RecordingCommsClient.Poll("c1", Answer("use SQLite", Thread)));
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            var reply = second.Comms.Notifications.Single();
            StringAssert.Contains(reply.Text, "cannot resume: its working tree changed while it was paused");
            Assert.AreEqual(Thread, reply.MessageThreadId);
            Assert.AreEqual(RunStatus.Paused, second.Index.Get(runId).Status);
            Assert.IsFalse(second.TryDequeue(out _), "a refused resume queues nothing");
            Assert.IsFalse((await ReadJournalAsync(runId).ConfigureAwait(false)).Any(e => e.Kind == IdeAnt.AskOwnerKind),
                "a refused answer is not journaled");
        }

        [TestMethod]
        public async Task PausedWithoutAFingerprint_TheNoticeAndEveryReplySayItCannotBeResumed_StopAndRestart()
        {
            // Arrange — the tree was too large (or unreadable) to fingerprint at the pause.
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _tree.Value = null;
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            _tree.Value = "tree-at-pause";

            // Act
            var result = await host.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);

            // Assert — no answer can ever resume it, so neither message suggests one.
            var notice = host.Comms.Notifications.Single();
            StringAssert.Contains(notice.Text, "cannot be resumed");
            StringAssert.Contains(notice.Text, "Stop the run and start it again");
            Assert.IsFalse(notice.Text.Contains("to resume", StringComparison.Ordinal), notice.Text);
            Assert.AreEqual(RunErrorCodes.Conflict, result.Error.Code);
            StringAssert.Contains(result.Error.Message, "cannot be resumed: its working tree could not be verified when it paused (too large:");
            StringAssert.Contains(result.Error.Message, "Stop the run and start it again");
            Assert.IsFalse(result.Error.Message.Contains("answer again", StringComparison.Ordinal), result.Error.Message);
            Assert.AreEqual(RunStatus.Paused, host.Index.Get(runId).Status);
        }

        // AB#879: a cause the owner can fix is named in the pause notice, not "too large".
        [TestMethod]
        public async Task PausedWithoutAFingerprintForAConfigPointer_TheNoticeNamesIt()
        {
            // Arrange
            const string refusal = "git config points git outside the checked files (core.hooksPath -> obj/hooks)";
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _tree.Value = null;
            _tree.Refusal = refusal;

            // Act
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            var notice = host.Comms.Notifications.Single();
            StringAssert.Contains(notice.Text, $"cannot be resumed: {refusal}. Stop the run and start it again.");
            Assert.IsFalse(notice.Text.Contains("too large", StringComparison.Ordinal), notice.Text);
            Assert.AreEqual(RunStatus.Paused, host.Index.Get(runId).Status);
        }

        [TestMethod]
        public async Task APauseTransitionThatFails_DoesNotEscapeTheExecutor_AndTheRunStaysRunning()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _tree.Fault = new InvalidOperationException("disk gone");
            _dispatcher.Enqueue(Pause(PausedStep));

            // Act
            var driven = await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(runId, driven, "the executor survives and can drain the next run");
            Assert.AreEqual(RunStatus.Running, host.Index.Get(runId).Status, "left for the next start to resume");
        }

        [TestMethod]
        public async Task WebUiAnswer_AfterTheWorkingTreeChanged_IsAConflictWithTheReason()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            _tree.Value = "edited";

            // Act
            var result = await host.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.Conflict, result.Error.Code);
            StringAssert.Contains(result.Error.Message, "working tree changed");
            Assert.AreEqual(RunStatus.Paused, host.Index.Get(runId).Status);
        }

        [TestMethod]
        public async Task ExpiredPause_IsStoppedByTheSweep_WithItsNotice_AndTheTopicClosed()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            _clock.Now += RunPause.DefaultTtl;

            // Act
            var expired = await host.Pauses.ExpireDueAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, expired);
            var record = host.Index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreEqual(RunInterruption.PauseExpiredReason, record.Error);
            Assert.IsNull(record.Pause);
            var notice = host.Comms.Notifications.Single(n => n.Text.Contains("finished", StringComparison.Ordinal));
            StringAssert.Contains(notice.Text, $"finished: {RunInterruption.PauseExpiredReason}");
            Assert.AreEqual(Thread, notice.MessageThreadId);
            CollectionAssert.AreEqual(new[] { (Thread, Channel) }, host.Comms.ClosedTopics);
        }

        [TestMethod]
        public async Task ExpiredPause_AtStartup_IsStopped_AndTheDrainSendsItsNotice()
        {
            // Arrange — the pause expired while the host was down.
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            _clock.Now += RunPause.DefaultTtl + TimeSpan.FromHours(1);

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunInterruption.PauseExpiredReason, second.Index.Get(runId).Error);
            var notice = second.Comms.Notifications.Single();
            StringAssert.Contains(notice.Text, $"finished: {RunInterruption.PauseExpiredReason}");
            Assert.AreEqual(Thread, notice.MessageThreadId);
            Assert.IsFalse(second.TryDequeue(out _));
        }

        [TestMethod]
        public async Task AnswerToAnExpiredPause_IsRefused_AndStopsTheRun()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            _clock.Now += RunPause.DefaultTtl;

            // Act
            var result = await host.Facade.AnswerAsync(runId, "too late").ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.Conflict, result.Error.Code);
            StringAssert.Contains(result.Error.Message, "pause expired");
            Assert.AreEqual(RunInterruption.PauseExpiredReason, host.Index.Get(runId).Error);
            Assert.IsFalse(host.TryDequeue(out _));
        }

        [TestMethod]
        public async Task ProjectPauseTtl_SetsTheExpiry()
        {
            // Arrange
            var project = _projects.Create(new ProjectDraft("p", _runsRoot, _runsRoot, Channel, RunMode.Governed, PauseTtlDays: 2)).Project;
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread, projectId: project.ProjectId).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));

            // Act
            await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(_clock.Now + TimeSpan.FromDays(2), host.Index.Get(runId).Pause.ExpiresAt);
        }

        [TestMethod]
        public async Task AnswerJournaledBeforeACrash_ButTheTreeChangedMeanwhile_IsRefusedAtStartup_AndTheOwnerIsToldInTheTopic()
        {
            // Arrange — the resume journaled its answer, the host died before the status write,
            // and the working tree changed before the next start.
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            await new RunStore(_runsRoot).AppendActivityAsync(
                new ActivityJournalEntry(Ulid.Parse(runId), PausedStep, IdeAnt.AskOwnerKind, "\"answered\"", _clock.Now),
                CancellationToken.None).ConfigureAwait(false);
            _tree.Value = "tree-after-a-commit";

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);

            // Assert
            Assert.IsFalse(second.TryDequeue(out _), "a drifted tree refuses the interrupted resume too");
            Assert.AreEqual(RunStatus.Paused, second.Index.Get(runId).Status);
            var notice = second.Comms.Notifications.Single();
            StringAssert.Contains(notice.Text, "cannot resume: its working tree changed while it was paused");
            Assert.AreEqual(Thread, notice.MessageThreadId, "the refusal goes into the run's topic, as on the live path");
        }

        [TestMethod]
        public async Task AfterAStartupRefusal_RestoringTheTreeAndAnsweringAgain_ResumesWithTheJournaledAnswer()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            await new RunStore(_runsRoot).AppendActivityAsync(
                new ActivityJournalEntry(Ulid.Parse(runId), PausedStep, IdeAnt.AskOwnerKind, "\"answered\"", _clock.Now),
                CancellationToken.None).ConfigureAwait(false);
            _tree.Value = "edited";
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);
            _tree.Value = "tree-at-pause";

            // Act
            var result = await second.Facade.AnswerAsync(runId, "a second answer").ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.IsTrue(second.TryDequeue(out var queued));
            Assert.AreEqual(runId, queued);
            var answers = (await ReadJournalAsync(runId).ConfigureAwait(false)).Where(e => e.Kind == IdeAnt.AskOwnerKind).ToList();
            Assert.AreEqual("\"answered\"", answers.Single().ResultJson, "the journaled answer stands; the later one is not written");
        }

        // Critic blocker on #211: a resumed run keeps its CreatedAt, and the AB#838 startup
        // pass used to fail a Pending row older than its 24h window — losing the answer.
        [TestMethod]
        public async Task ARunResumedDaysAfterItWasCreated_SurvivesARestartBeforeItIsDriven()
        {
            // Arrange — paused on day 0, answered on day 2, and the host restarts before the
            // executor picks it up.
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            _clock.Now += TimeSpan.FromDays(2);
            var answered = await first.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(answered.IsSuccess, answered.Error?.Message);
            Assert.AreEqual(RunStatus.Pending, second.Index.Get(runId).Status, "a resumed run is not stale for its creation time");
            Assert.IsTrue(second.TryDequeue(out var queued));
            Assert.AreEqual(runId, queued);
            Assert.AreEqual(_clock.Now, second.Index.Get(runId).ResumedAt);
        }

        [TestMethod]
        public async Task AResumedRunWithAJournaledAnswer_IsRequeued_EvenPastThePendingWindow()
        {
            // Arrange — answered, then the host stays down longer than the Pending window.
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            await first.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);
            _clock.Now += TimeSpan.FromDays(3);

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Pending, second.Index.Get(runId).Status, "the owner's answer is never thrown away as stale");
            Assert.IsTrue(second.TryDequeue(out var queued));
            Assert.AreEqual(runId, queued);
        }

        // SHOULD-FIX 2: a pause notice Comms could not deliver is owed, and the next start's
        // notice drain sends it, once.
        [TestMethod]
        public async Task APauseNoticeCommsCouldNotDeliver_IsSentOnceByTheNextStart()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            first.Comms.FailNotify = true;
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);
            var third = StartProcess();
            await third.StartupAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Paused, second.Index.Get(runId).Status);
            var notice = second.Comms.Notifications.Single();
            StringAssert.StartsWith(notice.Text, $"Run {RunText.ShortId(runId)} paused, waiting for your answer: {Question}");
            Assert.AreEqual(Thread, notice.MessageThreadId);
            Assert.AreEqual(0, third.Comms.Notifications.Count, "a delivered pause notice is not sent again");
        }

        [TestMethod]
        public async Task APauseNoticeCommsCouldNotDeliver_IsRetriedWithoutARestart_Once()
        {
            // Arrange
            var host = StartProcess();
            await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            host.Comms.FailNotify = true;
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            host.Comms.FailNotify = false;

            // Act — the sweeper's periodic pass.
            var sent = await host.Pauses.SendOwedPauseNoticesAsync(CancellationToken.None).ConfigureAwait(false);
            var again = await host.Pauses.SendOwedPauseNoticesAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, sent);
            Assert.AreEqual(0, again);
            Assert.AreEqual(1, host.Comms.Notifications.Count);
        }

        [TestMethod]
        public async Task AnswerJournaledBeforeACrash_IsFinishedByTheStartupScan()
        {
            // Arrange — the resume wrote the answer, then the host died before the status write.
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            await new RunStore(_runsRoot).AppendActivityAsync(
                new ActivityJournalEntry(Ulid.Parse(runId), PausedStep, IdeAnt.AskOwnerKind, "\"answered\"", _clock.Now),
                CancellationToken.None).ConfigureAwait(false);

            // Act
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(second.TryDequeue(out var queued));
            Assert.AreEqual(runId, queued);
            Assert.AreEqual(RunStatus.Pending, second.Index.Get(runId).Status);
            Assert.AreEqual(Thread, second.TopicMap.GetThreadId(runId), "the resumed run keeps its topic");
        }

        [TestMethod]
        public async Task ControlStopInTheTopic_StopsAPausedRun_AndClosesTheTopic()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            var second = StartProcess(RecordingCommsClient.Poll("c1", Control("stop", Thread)));
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            var record = second.Index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreEqual(RunInterruption.StoppedReason, record.Error);
            StringAssert.Contains(second.Comms.Notifications.Single().Text, "finished: Stopped");
            CollectionAssert.AreEqual(new[] { (Thread, Channel) }, second.Comms.ClosedTopics);
        }

        [TestMethod]
        public async Task HttpCancel_StopsAPausedRun()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);

            // Act
            var result = await host.Facade.CancelAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(RunStatus.Stopped, result.Value.Status);
            Assert.AreEqual(RunStatus.Stopped, host.Index.Get(runId).Status);
            CollectionAssert.AreEqual(new[] { (Thread, Channel) }, host.Comms.ClosedTopics);
        }

        [TestMethod]
        public async Task OutOfTopicAnswer_WithoutARunId_NeverResumesAPausedRun()
        {
            // Arrange — one paused run; the single-awaiter fallback must not pick it.
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            var second = StartProcess(RecordingCommsClient.Poll("c1", Answer("use SQLite", threadId: null)));
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Paused, second.Index.Get(runId).Status);
            Assert.IsFalse(second.TryDequeue(out _));
        }

        [TestMethod]
        public async Task OutOfTopicAnswer_WithoutARunId_RepliesWhichRunIsPaused()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            var second = StartProcess(RecordingCommsClient.Poll("c1", Answer("use SQLite", threadId: null)));
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            var reply = second.Comms.Notifications.Single();
            StringAssert.Contains(reply.Text, "1 paused run(s) are waiting for an answer; nothing was answered.");
            StringAssert.Contains(reply.Text, $"- {RunText.ShortId(runId)}");
        }

        // AB#840 short-id /answer: a paused run named by its short id is resumed through the
        // pause service (never the parked-awaiter path), with the id stripped from the answer.
        [TestMethod]
        public async Task ShortIdAnswer_OnAPausedRun_ResumesIt_WithTheIdStripped()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            var shortId = RunText.ShortId(runId);
            var second = StartProcess(RecordingCommsClient.Poll("c1", Answer($"{shortId} use SQLite", threadId: null, runShortId: shortId)));
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Pending, second.Index.Get(runId).Status);
            Assert.IsTrue(second.TryDequeue(out var queued));
            Assert.AreEqual(runId, queued);
            var answer = (await ReadJournalAsync(runId).ConfigureAwait(false)).Single(e => e.Kind == IdeAnt.AskOwnerKind);
            Assert.AreEqual("\"use SQLite\"", answer.ResultJson, "the short id is not part of the answer");
            StringAssert.StartsWith(second.Comms.Notifications.Single().Text, "Resuming run");
        }

        // AB#844: an unbound (HTTP-started) paused run is in scope from any chat, so its
        // short id resumes it there, through the pause service, with the id stripped.
        [TestMethod]
        public async Task ShortIdAnswer_OnAnUnboundPausedRun_ResumesIt_WithTheIdStripped()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartUnboundRunAsync().ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            Assert.AreEqual(RunStatus.Paused, first.Index.Get(runId).Status);
            var shortId = RunText.ShortId(runId);
            var second = StartProcess(RecordingCommsClient.Poll("c1", Answer($"{shortId} use SQLite", threadId: null, runShortId: shortId, channelId: "project-b")));
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Pending, second.Index.Get(runId).Status);
            Assert.IsTrue(second.TryDequeue(out var queued));
            Assert.AreEqual(runId, queued);
            var answer = (await ReadJournalAsync(runId).ConfigureAwait(false)).Single(e => e.Kind == IdeAnt.AskOwnerKind);
            Assert.AreEqual("\"use SQLite\"", answer.ResultJson, "the short id is not part of the answer");
            StringAssert.StartsWith(second.Comms.Notifications.Single().Text, "Resuming run");
        }

        [TestMethod]
        public async Task ShortIdAnswer_OnAPausedRun_AfterTheTreeChanged_IsRefused()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            _tree.Value = "edited";
            var shortId = RunText.ShortId(runId);
            var second = StartProcess(RecordingCommsClient.Poll("c1", Answer($"{shortId} use SQLite", threadId: null, runShortId: shortId)));
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Paused, second.Index.Get(runId).Status);
            Assert.IsFalse(second.TryDequeue(out _));
            StringAssert.Contains(second.Comms.Notifications.Single().Text, "cannot resume: its working tree changed while it was paused");
        }

        [TestMethod]
        public async Task AnswerNamingThePausedRun_FromAnotherChannel_DoesNotResumeIt()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            var answer = Answer("use SQLite", threadId: null, runId, channelId: "project-b");
            var second = StartProcess(RecordingCommsClient.Poll("c1", answer));
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Paused, second.Index.Get(runId).Status, "a run is only resumed from its own channel");
        }

        [TestMethod]
        public async Task AnswerNamingThePausedRun_OnItsChannel_ResumesIt()
        {
            // Arrange — no topic, an explicit run id (the Comms short-id /answer path).
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            var answer = Answer("use SQLite", threadId: null, runId);
            var second = StartProcess(RecordingCommsClient.Poll("c1", answer));
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            await second.Consumer.PollLoopAsync(string.Empty, second.Comms.DrainToken).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Pending, second.Index.Get(runId).Status);
            Assert.IsTrue(second.TryDequeue(out var queued));
            Assert.AreEqual(runId, queued);
        }

        [TestMethod]
        public async Task PausedRun_IsListedAsActive_WithItsQuestionAndExpiry()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);

            // Act
            var active = await host.Facade.GetRunsAsync(activeOnly: true).ConfigureAwait(false);

            // Assert
            var run = active.Value.Single();
            Assert.AreEqual(runId, run.RunId);
            Assert.AreEqual(RunStatus.Paused, run.Status);
            Assert.AreEqual(Question, run.PendingQuestion);
            Assert.AreEqual(_clock.Now + RunPause.DefaultTtl, run.PauseExpiresAt);
        }

        [TestMethod]
        public async Task AnswerToAPausedRun_WhoseJournalDoesNotVerify_IsRefused_AndTheRunFails()
        {
            // Arrange — AB#849: production wiring (signed journal); the paused run's journal holds
            // an unsigned line (written before signing, or planted). The answer is not written into it.
            var host = StartSignedProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            await new RunStore(_runsRoot).AppendActivityAsync(
                new ActivityJournalEntry(Ulid.Parse(runId), 1, "verify", "{\"exitCode\":0}", _clock.Now),
                CancellationToken.None).ConfigureAwait(false);

            // Act
            var result = await host.Facade.AnswerAsync(runId, "Postgres").ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.IsFalse(host.TryDequeue(out _), "nothing is resumed on an untrusted journal");
            Assert.AreEqual(RunStatus.Failed, host.Index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.JournalFailedReason, host.Index.Get(runId).Error);
            Assert.IsFalse((await File.ReadAllTextAsync(Path.Combine(_runsRoot, runId, RunStore.JournalFileName)).ConfigureAwait(false)).Contains("Postgres", StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task PausedRunWhoseJournalDoesNotVerify_FailsAtStartup()
        {
            // Arrange — AB#849: the planted line is a journaled answer; startup does not trust it.
            var first = StartSignedProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            await new RunStore(_runsRoot).AppendActivityAsync(
                new ActivityJournalEntry(Ulid.Parse(runId), PausedStep, IdeAnt.AskOwnerKind, "\"planted\"", _clock.Now),
                CancellationToken.None).ConfigureAwait(false);

            // Act
            var second = StartSignedProcess();
            await second.StartupAsync().ConfigureAwait(false);

            // Assert
            Assert.IsFalse(second.TryDequeue(out _));
            Assert.AreEqual(RunStatus.Failed, second.Index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.JournalFailedReason, second.Index.Get(runId).Error);
        }

        [TestMethod]
        public async Task JournalFailureDuringADrive_FailsTheRun_WithTheJournalReason()
        {
            // Arrange — AB#849: the Ant found the journal untrusted (or cut after the run started).
            var host = StartSignedProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(() => throw new JournalVerificationException("cut"));

            // Act
            await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, host.Index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.JournalFailedReason, host.Index.Get(runId).Error);
        }

        // AB#887: the resume checked the tree, then the run waited in the serial queue behind
        // another run, whose code changed the tree. The executor checks again when it picks
        // the run up: back to Paused with the resume refusal's reason, never driven.
        [TestMethod]
        public async Task ResumedRunQueuedBehindAnotherRun_WhoseCodeChangesTheTree_GoesBackToPaused_AndNeverRuns()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            var other = await host.StartUnboundRunAsync().ConfigureAwait(false);
            var answered = await host.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);
            _dispatcher.Enqueue(() =>
            {
                _tree.Value = "edited-by-the-other-run";
                return Succeeded(Ulid.Parse(other));
            });
            host.Comms.Notifications.Clear();

            // Act
            var firstDrive = await host.DriveNextAsync().ConfigureAwait(false);
            var secondDrive = await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(answered.IsSuccess, answered.Error?.Message);
            Assert.AreEqual(other, firstDrive, "control: the other run was ahead in the queue");
            Assert.AreEqual(runId, secondDrive, "control: the resumed run was picked up");
            Assert.AreEqual(2, _dispatcher.Drives, "the paused run's first drive and the other run; the resumed run is never driven");
            var record = host.Index.Get(runId);
            Assert.AreEqual(RunStatus.Paused, record.Status, "back to Paused, not failed");
            Assert.AreEqual(new RunPause(PausedStep, Question, _clock.Now, _clock.Now + RunPause.DefaultTtl, "tree-at-pause"), record.Pause);
            var notice = host.Comms.Notifications.Single(n => n.MessageThreadId == Thread);
            StringAssert.Contains(notice.Text, $"Run {RunText.ShortId(runId)} cannot resume: its working tree changed while it was paused");
            var answer = (await ReadJournalAsync(runId).ConfigureAwait(false)).Single(e => e.Kind == IdeAnt.AskOwnerKind);
            Assert.AreEqual("\"use SQLite\"", answer.ResultJson, "the journaled answer stays for the next resume");
        }

        // AB#887: an answered run still Pending at a restart is re-queued by the startup scan
        // whatever its age, and the tree may have changed while the host was down.
        [TestMethod]
        public async Task AnsweredRunRequeuedAtRestart_WithTheTreeChanged_GoesBackToPaused_AndNeverRuns()
        {
            // Arrange
            var first = StartProcess();
            var runId = await first.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await first.DriveNextAsync().ConfigureAwait(false);
            var answered = await first.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);
            _tree.Value = "edited-while-the-host-was-down";
            var second = StartProcess();
            await second.StartupAsync().ConfigureAwait(false);

            // Act
            var driven = await second.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(answered.IsSuccess, answered.Error?.Message);
            Assert.AreEqual(runId, driven, "control: the startup scan re-queued the answered run");
            Assert.AreEqual(1, _dispatcher.Drives, "only the drive that paused it");
            Assert.AreEqual(RunStatus.Paused, second.Index.Get(runId).Status, "back to Paused, not failed");
            var notice = second.Comms.Notifications.Single(n => n.MessageThreadId == Thread);
            StringAssert.Contains(notice.Text, "cannot resume: its working tree changed while it was paused");
        }

        // AB#887: build output planted after the resume's purge is cleared again when the run
        // is picked up, before anything is built.
        [TestMethod]
        public async Task ResumedRunWithTheTreeUnchanged_IsPurgedWhenPickedUp_AndRuns()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            await host.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);
            var obj = Path.Combine(_workDir, "tests", "App.Tests", "obj");
            Directory.CreateDirectory(obj);
            await File.WriteAllTextAsync(Path.Combine(obj, "App.Tests.csproj.nuget.g.targets"), "<Project />").ConfigureAwait(false);
            bool? objAtDispatch = null;
            _dispatcher.Enqueue(() =>
            {
                objAtDispatch = Directory.Exists(obj);
                return Succeeded(Ulid.Parse(runId));
            });

            // Act
            await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(false, objAtDispatch, "obj/ planted after the resume is gone before the run builds");
            Assert.AreEqual(RunStatus.Succeeded, host.Index.Get(runId).Status);
            Assert.AreEqual(2, _dispatcher.Drives);
        }

        [TestMethod]
        public async Task ResumedRunWhoseBuildOutputCannotBeCleared_GoesBackToPaused_AndNeverRuns()
        {
            // Arrange
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("only Windows keeps an open file from being deleted.");
            }

            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            await host.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);
            var locked = Path.Combine(_workDir, "tests", "App.Tests", "obj", "locked.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(locked));
            await File.WriteAllTextAsync(locked, "held").ConfigureAwait(false);
            host.Comms.Notifications.Clear();

            // Act
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await host.DriveNextAsync().ConfigureAwait(false);
            }

            // Assert
            Assert.AreEqual(1, _dispatcher.Drives, "only the drive that paused it");
            Assert.AreEqual(RunStatus.Paused, host.Index.Get(runId).Status, "back to Paused, not failed");
            var notice = host.Comms.Notifications.Single(n => n.MessageThreadId == Thread);
            StringAssert.Contains(notice.Text, "cannot resume: build output could not be cleared (tests/App.Tests/obj/locked.txt:");
        }

        // AB#887: the check is for resumed runs only; a run never paused is not fingerprinted
        // (a fault here would surface) and keeps its build output.
        [TestMethod]
        public async Task FreshRunNeverPaused_IsNotCheckedOrPurged_AndRuns()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            var built = Path.Combine(_workDir, "tests", "App.Tests", "obj", "project.assets.json");
            Directory.CreateDirectory(Path.GetDirectoryName(built));
            await File.WriteAllTextAsync(built, "{}").ConfigureAwait(false);
            _tree.Fault = new InvalidOperationException("a run never paused must not be fingerprinted");

            // Act
            await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Succeeded, host.Index.Get(runId).Status);
            Assert.AreEqual(1, _dispatcher.Drives);
            Assert.IsTrue(File.Exists(built), "a fresh run's build output is not cleared");
        }

        // AB#887: the dequeue refusal keeps the journaled answer, so restoring the tree and
        // answering again resumes with that answer, as after a startup refusal.
        [TestMethod]
        public async Task AfterADequeueRefusal_RestoringTheTreeAndAnsweringAgain_RunsWithTheJournaledAnswer()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            await host.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);
            _tree.Value = "edited";
            await host.DriveNextAsync().ConfigureAwait(false);
            _tree.Value = "tree-at-pause";

            // Act
            var again = await host.Facade.AnswerAsync(runId, "a second answer").ConfigureAwait(false);
            var driven = await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(again.IsSuccess, again.Error?.Message);
            Assert.AreEqual(runId, driven);
            Assert.AreEqual(RunStatus.Succeeded, host.Index.Get(runId).Status);
            Assert.AreEqual(2, _dispatcher.Drives, "the first drive, then the one resume that ran");
            var answer = (await ReadJournalAsync(runId).ConfigureAwait(false)).Single(e => e.Kind == IdeAnt.AskOwnerKind);
            Assert.AreEqual("\"use SQLite\"", answer.ResultJson, "the journaled answer stands; the later one is not written");
        }

        // AB#887: a host shutdown while the executor checks a resumed run leaves it Pending
        // with its pause, so the next start re-queues it and checks it again.
        [TestMethod]
        public async Task HostShutdownDuringTheCheck_LeavesTheResumedRunPendingWithItsPause()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            await host.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);
            using var stopping = new CancellationTokenSource();
            await stopping.CancelAsync().ConfigureAwait(false);

            // Act
            await Assert.ThrowsAsync<OperationCanceledException>(() => host.DriveNextAsync(stopping.Token)).ConfigureAwait(false);

            // Assert
            var record = host.Index.Get(runId);
            Assert.AreEqual(RunStatus.Pending, record.Status, "not ended Interrupted, which would drop its pause");
            Assert.AreEqual("tree-at-pause", record.ResumedPause?.Fingerprint, "the pause stays for the next start's check");
            Assert.AreEqual(1, _dispatcher.Drives);
        }

        // AB#887: the claim of a resumed run that passes the check clears the kept pause.
        [TestMethod]
        public async Task ResumedRunThatPassesTheCheck_IsClaimed_AndKeepsNoPause()
        {
            // Arrange
            var host = StartProcess();
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            _dispatcher.Enqueue(Pause(PausedStep + 2));
            await host.DriveNextAsync().ConfigureAwait(false);
            await host.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);
            var queued = host.Index.Get(runId);

            // Act
            await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(new RunPause(PausedStep, Question, _clock.Now, _clock.Now + RunPause.DefaultTtl, "tree-at-pause"), queued.ResumedPause, "control: kept while queued");
            Assert.IsNull(queued.Pause, "a queued run is not Paused");
            var pausedAgain = host.Index.Get(runId);
            Assert.AreEqual(RunStatus.Paused, pausedAgain.Status);
            Assert.AreEqual(PausedStep + 2, pausedAgain.Pause.Step, "the later pause, not the kept one");
            Assert.IsNull(pausedAgain.ResumedPause);
        }

        // AB#887 (review nit): the executor decides on the refusal's own write, not on a re-read
        // after the pause gate is released. An owner answer that lands right after a refusal
        // (the run Pending and queued again) must not be taken for a final run.
        [TestMethod]
        public async Task OwnerAnswerRightAfterADequeueRefusal_KeepsTheTopicOpen_AndTheRunRuns()
        {
            // Arrange
            AnswerRightAfterARefusal answering = null;
            var host = StartProcess(pauses => answering = new AnswerRightAfterARefusal(pauses, _tree, "tree-at-pause"));
            var runId = await host.StartBoundRunAsync(Thread).ConfigureAwait(false);
            _dispatcher.Enqueue(Pause(PausedStep));
            await host.DriveNextAsync().ConfigureAwait(false);
            await host.Facade.AnswerAsync(runId, "use SQLite").ConfigureAwait(false);
            _tree.Value = "edited";

            // Act
            await host.DriveNextAsync().ConfigureAwait(false);
            var afterTheRefusal = host.Index.Get(runId).Status;
            var closedAfterTheRefusal = host.Comms.ClosedTopics.Count;
            var driven = await host.DriveNextAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.AlreadyAnswered, answering.Answer?.Status, "control: the answer landed after the refusal");
            Assert.AreEqual(RunStatus.Pending, afterTheRefusal, "control: the answer queued the run again");
            Assert.AreEqual(0, closedAfterTheRefusal, "the run's topic stays open for the run the answer queued");
            Assert.AreEqual(runId, driven);
            Assert.AreEqual(RunStatus.Succeeded, host.Index.Get(runId).Status);
            CollectionAssert.AreEqual(new[] { (Thread, Channel) }, host.Comms.ClosedTopics, "closed once, when the run finished");
        }

        private Process StartProcess(params InboxPollResult[] polls)
            => new(_options, new RunStore(_runsRoot), _clock, _tree, _dispatcher, _projects, polls, _workDir);

        private Process StartProcess(Func<IRunPauseService, IRunPauseService> decoratePauses)
            => new(_options, new RunStore(_runsRoot), _clock, _tree, _dispatcher, _projects, [], _workDir, decoratePauses);

        private Process StartSignedProcess()
            => new(_options, SignedRunStores.Create(_runsRoot), _clock, _tree, _dispatcher, _projects, [], _workDir);

        private async Task<IReadOnlyList<ActivityJournalEntry>> ReadJournalAsync(string runId)
            => await new RunStore(_runsRoot).ReadJournalAsync(Ulid.Parse(runId), CancellationToken.None).ConfigureAwait(false);

        private static Func<Outcome> Pause(int step) => () => throw new RunPausedException(step, Question);

        private static InboundMessage Answer(string text, int? threadId, string runId = null, string channelId = Channel, string runShortId = null) => new()
        {
            Id = Guid.NewGuid(),
            RunId = runId ?? threadId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? Guid.NewGuid().ToString("N"),
            Kind = InboundKind.Answer,
            Text = text,
            MessageThreadId = threadId,
            ChannelId = channelId,
            RunShortId = runShortId,
            ReceivedAtUtc = DateTimeOffset.UtcNow,
        };

        private static InboundMessage Control(string text, int? threadId) => new()
        {
            Id = Guid.NewGuid(),
            RunId = threadId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? Guid.NewGuid().ToString("N"),
            Kind = InboundKind.Control,
            Text = text,
            MessageThreadId = threadId,
            ChannelId = Channel,
            ReceivedAtUtc = DateTimeOffset.UtcNow,
        };

        private static Outcome Succeeded(Ulid runId) => new(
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
            FailureHandling: null);

        // One host lifetime: the production singletons over the shared database file and
        // run tree. The executor resolves the pause service from its scope, as in production.
        private sealed class Process
        {
            private readonly ServiceProvider _provider;

            public string WorkDir { get; }

            public Process(
                DbContextOptions<AQueenContext> options,
                RunStore runStore,
                TimeProvider clock,
                IWorkingTreeFingerprint fingerprint,
                IRunModeDispatcher dispatcher,
                IProjectStore projects,
                InboxPollResult[] polls,
                string workDir,
                Func<IRunPauseService, IRunPauseService> decoratePauses = null)
            {
                WorkDir = workDir;
                Comms = new RecordingCommsClient(polls);
                var services = new ServiceCollection();
                services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
                services.AddSingleton(clock);
                services.AddSingleton<IDbContextFactory<AQueenContext>>(new FileContextFactory(options));
                services.AddSingleton<IRunIndex, EfRunIndex>();
                services.AddSingleton<IRunBindingStore, EfRunBindingStore>();
                services.AddSingleton<IInboxReceiptStore, EfInboxReceiptStore>();
                services.AddSingleton(projects);
                services.AddSingleton(runStore);
                services.AddSingleton<RunQueue>();
                services.AddSingleton<IRunTopicMap, RunTopicMap>();
                services.AddSingleton<IRunChannelMap, RunChannelMap>();
                services.AddSingleton<IRunCompletionNotifier, OwnerRunCompletionNotifier>();
                services.AddSingleton<IRunCancellationRegistry, RunCancellationRegistry>();
                services.AddSingleton<IRunInputAwaiter, StubRunInputAwaiter>();
                services.AddSingleton(dispatcher);
                services.AddSingleton(fingerprint);
                if (decoratePauses is null)
                {
                    services.AddSingleton<IRunPauseService, RunPauseService>();
                }
                else
                {
                    services.AddSingleton<RunPauseService>();
                    services.AddSingleton(sp => decoratePauses(sp.GetRequiredService<RunPauseService>()));
                }

                services.AddSingleton(StubWorkingDirPolicy.Unconfigured);
                services.AddSingleton(Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = DefaultChannel }));
                services.AddSingleton(Options.Create(new RunResumptionOptions()));
                services.AddScoped<ICommsClient>(_ => Comms);
                services.AddScoped<IRunFacade, RunFacade>();
                services.AddScoped<IRunChannelBinder, RunChannelBinder>();
                services.AddScoped(_ => PhaseRecorders.For(runStore));
                services.AddSingleton<RunResumptionService>();
                services.AddSingleton<RunExecutionService>();
                services.AddSingleton<CommsInboxConsumer>();
                _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
                Facade = _provider.CreateScope().ServiceProvider.GetRequiredService<IRunFacade>();
            }

            public RecordingCommsClient Comms { get; }

            public IRunFacade Facade { get; }

            public IRunIndex Index => _provider.GetRequiredService<IRunIndex>();

            public IRunBindingStore Bindings => _provider.GetRequiredService<IRunBindingStore>();

            public IRunTopicMap TopicMap => _provider.GetRequiredService<IRunTopicMap>();

            public IRunCompletionNotifier Notifier => _provider.GetRequiredService<IRunCompletionNotifier>();

            public IRunPauseService Pauses => _provider.GetRequiredService<IRunPauseService>();

            public CommsInboxConsumer Consumer => _provider.GetRequiredService<CommsInboxConsumer>();

            private RunQueue Queue => _provider.GetRequiredService<RunQueue>();

            public bool TryDequeue(out string runId) => Queue.TryDequeue(out runId);

            // Drives the next queued run the way the executor's loop does; null when the
            // queue is empty.
            public Task<string> DriveNextAsync() => DriveNextAsync(CancellationToken.None);

            public async Task<string> DriveNextAsync(CancellationToken stoppingToken)
            {
                if (!Queue.TryDequeue(out var runId))
                {
                    return null;
                }

                await _provider.GetRequiredService<RunExecutionService>().ExecuteRunAsync(runId, stoppingToken).ConfigureAwait(false);
                return runId;
            }

            public async Task StartupAsync()
            {
                var resumption = _provider.GetRequiredService<RunResumptionService>();
                await resumption.StartAsync(CancellationToken.None).ConfigureAwait(false);
                await resumption.NoticeDrain.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }

            // Registered and enqueued as an HTTP RunFacade.StartRunAsync does: no channel, no binding.
            public async Task<string> StartUnboundRunAsync()
            {
                var runId = Index.Register("ship the feature", WorkDir).RunId;
                await Queue.EnqueueAsync(runId, CancellationToken.None).ConfigureAwait(false);
                return runId;
            }

            // Registered and enqueued as RunFacade.StartRunAsync does, then bound to its topic.
            public async Task<string> StartBoundRunAsync(int threadId, string channelId = Channel, string projectId = null)
            {
                var runId = Index.Register("ship the feature", WorkDir, channelId, projectId: projectId).RunId;
                await Queue.EnqueueAsync(runId, CancellationToken.None).ConfigureAwait(false);
                Comms.FixedThreadId = threadId;
                using var scope = _provider.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IRunChannelBinder>()
                    .BindAsync(runId, "ship the feature", channelId, CancellationToken.None)
                    .ConfigureAwait(false);
                Comms.Notifications.Clear();
                return runId;
            }
        }

        // The real pause service, except that right after the executor's check refuses a run,
        // the tree is restored and the owner answers again (as a Telegram answer landing in
        // that moment would), before the executor acts on the refusal.
        private sealed class AnswerRightAfterARefusal(IRunPauseService inner, FixedFingerprint tree, string restoredTree) : IRunPauseService
        {
            public RunResumeResult? Answer { get; private set; }

            public async Task<RunStartCheck> CheckBeforeStartAsync(string runId, CancellationToken ct)
            {
                var check = await inner.CheckBeforeStartAsync(runId, ct).ConfigureAwait(false);
                if (check.Refusal is not null)
                {
                    tree.Value = restoredTree;
                    Answer = await inner.ResumeAsync(runId, "a later answer", ct).ConfigureAwait(false);
                }

                return check;
            }

            public Task<bool> PauseAsync(string runId, int step, string question, CancellationToken ct) => inner.PauseAsync(runId, step, question, ct);

            public bool IsPaused(string runId) => inner.IsPaused(runId);

            public Task<RunResumeResult> ResumeAsync(string runId, string answer, CancellationToken ct) => inner.ResumeAsync(runId, answer, ct);

            public Task<bool> StopAsync(string runId, CancellationToken ct) => inner.StopAsync(runId, ct);

            public Task<int> ExpireDueAsync(CancellationToken ct) => inner.ExpireDueAsync(ct);

            public Task<RunResumeResult> FinishInterruptedResumeAsync(string runId, CancellationToken ct) => inner.FinishInterruptedResumeAsync(runId, ct);

            public Task<int> SendOwedPauseNoticesAsync(CancellationToken ct) => inner.SendOwedPauseNoticesAsync(ct);
        }

        // Each drive takes the next scripted step (a pause throws RunPausedException, as the
        // Queen does); with none left, the run succeeds.
        private sealed class ScriptedDispatcher : IRunModeDispatcher
        {
            private readonly Queue<Func<Outcome>> _steps = new();

            public int Drives { get; private set; }

            public void Enqueue(Func<Outcome> step) => _steps.Enqueue(step);

            public Task<Outcome> DispatchAsync(
                RunMode mode, Ulid runId, string goal, string workingDir,
                DomainContext domain, IServiceProvider scope, CancellationToken ct)
            {
                Drives++;
                return Task.FromResult(_steps.TryDequeue(out var step) ? step() : Succeeded(runId));
            }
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
