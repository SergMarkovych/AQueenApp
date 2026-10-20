using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Persistence;

// AB#812: the phase recorder writes runs/<runId>/progress.json on every stage entry,
// keeps an ordered history, rewrites the file atomically and never lets an IO failure
// reach the run.
[TestClass]
public class RunPhaseRecorderTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-19T09:00:00+00:00");

    private string _root;

    [TestInitialize]
    public void Setup()
        => _root = Path.Combine(Path.GetTempPath(), $"aqueen-runstore-progress-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { File.Delete(_root); } catch (IOException) { }
    }

    [TestMethod]
    public void Enter_WritesProgressJson_WithTheEnteredPhase()
    {
        // Retrieve
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();

        // Capture
        recorder.Enter(runId, RunPhase.Planning);

        // Assert
        var progress = store.TryReadProgress(runId);
        Assert.IsNotNull(progress, "progress.json must exist after the first stage entry.");
        Assert.AreEqual(runId.Value, progress.RunId);
        Assert.AreEqual(RunPhase.Planning, progress.Phase);
        Assert.AreEqual(Start, progress.PhaseStartedAt);
    }

    [TestMethod]
    public void Enter_SeveralStages_HistoryAccumulatesInOrderWithStartTimes()
    {
        // Retrieve
        var store = new RunStore(_root);
        var clock = new TestClock(Start);
        var recorder = new RunPhaseRecorder(store, clock, new CapturingLogger());
        var runId = Ulid.New();

        // Capture
        recorder.Enter(runId, RunPhase.Planning);
        clock.Advance(TimeSpan.FromSeconds(2));
        recorder.Enter(runId, RunPhase.Acting);
        clock.Advance(TimeSpan.FromSeconds(30));
        recorder.Enter(runId, RunPhase.Critic);

        // Assert
        var progress = store.TryReadProgress(runId);
        Assert.IsNotNull(progress);
        Assert.AreEqual(RunPhase.Critic, progress.Phase, "Phase is the most recently entered stage.");
        Assert.AreEqual(Start.AddSeconds(32), progress.PhaseStartedAt);
        CollectionAssert.AreEqual(
            new[] { RunPhase.Planning, RunPhase.Acting, RunPhase.Critic },
            progress.History.Select(m => m.Phase).ToArray());
        CollectionAssert.AreEqual(
            new[] { Start, Start.AddSeconds(2), Start.AddSeconds(32) },
            progress.History.Select(m => m.StartedAt).ToArray());
    }

    [TestMethod]
    public void Enter_Rewrite_LeavesNoTmpFileBehind()
    {
        // Retrieve
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();

        // Capture
        recorder.Enter(runId, RunPhase.Planning);
        recorder.Enter(runId, RunPhase.Acting);

        // Assert
        var runDir = store.RunDirectory(runId);
        CollectionAssert.AreEqual(
            new[] { "progress.json" },
            Directory.GetFiles(runDir).Select(Path.GetFileName).ToArray(),
            "the .tmp sibling must be moved over progress.json, not left beside it.");
    }

    [TestMethod]
    public void Enter_ProgressJson_UsesSnakeCaseWireNames()
    {
        // Retrieve
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();

        // Capture
        recorder.Enter(runId, RunPhase.ReferenceTests);

        // Assert
        var json = File.ReadAllText(Path.Combine(store.RunDirectory(runId), "progress.json"));
        StringAssert.Contains(json, "\"phase\":\"reference_tests\"");
        StringAssert.Contains(json, "\"history\":[{\"phase\":\"reference_tests\"");
    }

    [TestMethod]
    public void Enter_WhenRunsRootIsUnwritable_SwallowsAndLogs()
    {
        // Retrieve — the runs root is a FILE, so creating the run directory throws an
        // IOException deterministically on every OS.
        File.WriteAllText(_root, "not a directory");
        var logger = new CapturingLogger();
        var recorder = new RunPhaseRecorder(new RunStore(_root), new TestClock(Start), logger);

        // Capture
        recorder.Enter(Ulid.New(), RunPhase.Planning);

        // Assert
        Assert.AreEqual(1, logger.Warnings.Count, "the failed write is logged, not thrown.");
    }

    [TestMethod]
    public void Enter_AfterAFailedWrite_NextWriteCarriesTheFullHistory()
    {
        // Retrieve — the first write fails, then the root becomes writable.
        File.WriteAllText(_root, "not a directory");
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();
        recorder.Enter(runId, RunPhase.Planning);
        File.Delete(_root);

        // Capture
        recorder.Enter(runId, RunPhase.Acting);

        // Assert
        var progress = store.TryReadProgress(runId);
        Assert.IsNotNull(progress);
        CollectionAssert.AreEqual(
            new[] { RunPhase.Planning, RunPhase.Acting },
            progress.History.Select(m => m.Phase).ToArray(),
            "the phase whose write failed is still in the history the next write persists.");
    }

    [TestMethod]
    public void TryReadProgress_NoStageRecorded_ReturnsNull()
    {
        // Retrieve
        var store = new RunStore(_root);

        // Capture
        var progress = store.TryReadProgress(Ulid.New());

        // Assert
        Assert.IsNull(progress);
    }

    [TestMethod]
    public void Enter_WhileAReaderHoldsTheFileWithShareDelete_StillReplacesIt()
    {
        // Retrieve — a reader opened the way TryReadProgress opens, held across the write.
        var store = new RunStore(_root);
        var logger = new CapturingLogger();
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), logger);
        var runId = Ulid.New();
        recorder.Enter(runId, RunPhase.Planning);
        var path = Path.Combine(store.RunDirectory(runId), "progress.json");

        // Capture
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            recorder.Enter(runId, RunPhase.Acting);
        }

        // Assert
        Assert.AreEqual(0, logger.Warnings.Count, "the swap must not be blocked by a FileShare.Delete reader.");
        Assert.AreEqual(RunPhase.Acting, store.TryReadProgress(runId)?.Phase);
    }

    [TestMethod]
    public void Enter_WhileAReaderHoldsTheFileWithoutShareDelete_NeverThrowsOrLeavesTmp()
    {
        // Retrieve — a reader that does NOT allow delete. Windows refuses the swap (the
        // recorder logs and moves on); other platforms allow it. Either way the run is
        // unaffected and no .tmp is left behind.
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();
        recorder.Enter(runId, RunPhase.Planning);
        var runDir = store.RunDirectory(runId);

        // Capture
        using (new FileStream(Path.Combine(runDir, "progress.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            recorder.Enter(runId, RunPhase.Acting);
        }

        // Assert
        CollectionAssert.AreEqual(
            new[] { "progress.json" },
            Directory.GetFiles(runDir).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public void WriteProgress_WhileTheProgressReaderHoldsTheFile_Succeeds()
    {
        // Retrieve — hold the file open exactly the way TryReadProgress opens it. Fails
        // on Windows if that open ever drops FileShare.Delete (the swap would be refused).
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();
        recorder.Enter(runId, RunPhase.Planning);
        var path = Path.Combine(store.RunDirectory(runId), "progress.json");

        // Capture
        using (RunStore.OpenProgressForRead(path))
        {
            store.WriteProgress(new RunProgress(runId.Value, RunPhase.Acting, Start, [new RunPhaseMark(RunPhase.Acting, Start)]));
        }

        // Assert
        Assert.AreEqual(RunPhase.Acting, store.TryReadProgress(runId)?.Phase);
    }

    [TestMethod]
    public void Enter_TerminalPhase_RetriesUntilABlockingReaderLetsGo()
    {
        // Retrieve — a reader WITHOUT FileShare.Delete blocks the swap on Windows. The
        // injected retry wait releases it, so the terminal mark lands on a later attempt
        // (on other platforms the first attempt already succeeds).
        var store = new RunStore(_root);
        var logger = new CapturingLogger();
        var runId = Ulid.New();
        new RunPhaseRecorder(store, new TestClock(Start), logger).Enter(runId, RunPhase.Planning);
        var blockingReader = new FileStream(
            Path.Combine(store.RunDirectory(runId), "progress.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), logger, _ => blockingReader.Dispose());

        // Capture
        try
        {
            recorder.Enter(runId, RunPhase.Finished);
        }
        finally
        {
            blockingReader.Dispose();
        }

        // Assert
        Assert.AreEqual(RunPhase.Finished, store.TryReadProgress(runId)?.Phase, "nothing writes after a terminal phase, so it must land.");
        Assert.AreEqual(0, logger.Warnings.Count);
    }

    [TestMethod]
    public void Enter_TerminalPhaseThatNeverLands_RetriesFiveTimesThenLogs()
    {
        // Retrieve — the runs root is a file, so every attempt fails.
        File.WriteAllText(_root, "not a directory");
        var logger = new CapturingLogger();
        var waits = 0;
        var recorder = new RunPhaseRecorder(new RunStore(_root), new TestClock(Start), logger, _ => waits++);

        // Capture
        recorder.Enter(Ulid.New(), RunPhase.Failed);

        // Assert
        Assert.AreEqual(4, waits, "five attempts means four waits between them.");
        Assert.AreEqual(1, logger.Warnings.Count);
    }

    [TestMethod]
    public void Enter_NonTerminalPhase_IsNotRetried()
    {
        // Retrieve — the runs root is a file, so the write fails.
        File.WriteAllText(_root, "not a directory");
        var waits = 0;
        var recorder = new RunPhaseRecorder(new RunStore(_root), new TestClock(Start), new CapturingLogger(), _ => waits++);

        // Capture
        recorder.Enter(Ulid.New(), RunPhase.Acting);

        // Assert
        Assert.AreEqual(0, waits, "a later stage's write repairs a missed non-terminal one; no need to wait.");
    }

    [TestMethod]
    public void Enter_WhenTheClockThrowsANonIoException_SwallowsAndLogs()
    {
        // Retrieve — a failure that is not IO; the Queen's Enter calls have no outer catch.
        var logger = new CapturingLogger();
        var recorder = new RunPhaseRecorder(new RunStore(_root), new ThrowingClock(), logger);

        // Capture
        recorder.Enter(Ulid.New(), RunPhase.Planning);

        // Assert
        Assert.AreEqual(1, logger.Warnings.Count, "any recording failure is logged, never thrown into the run.");
    }

    [TestMethod]
    public void TryReadProgress_FileOverTheSizeCap_ReturnsNullWithoutParsing()
    {
        // Retrieve — valid JSON padded past the cap, so only the size check can reject it.
        var store = new RunStore(_root);
        var runId = Ulid.New();
        Directory.CreateDirectory(store.RunDirectory(runId));
        var padded = "{\"runId\":\"" + runId.Value + "\",\"phase\":\"acting\",\"phaseStartedAt\":\"2026-10-19T09:00:00+00:00\",\"history\":[]}"
            + new string(' ', RunStore.MaxProgressBytes);
        File.WriteAllText(Path.Combine(store.RunDirectory(runId), "progress.json"), padded);

        // Capture
        var progress = store.TryReadProgress(runId);

        // Assert
        Assert.IsNull(progress);
    }

    [TestMethod]
    public void TryReadProgress_CorruptFile_ReturnsNull()
    {
        // Retrieve
        var store = new RunStore(_root);
        var runId = Ulid.New();
        Directory.CreateDirectory(store.RunDirectory(runId));
        File.WriteAllText(Path.Combine(store.RunDirectory(runId), "progress.json"), "{\"phase\":");

        // Capture
        var progress = store.TryReadProgress(runId);

        // Assert
        Assert.IsNull(progress);
    }

    [TestMethod]
    public void EnterIfRunStarted_NoRunTree_WritesNothing()
    {
        // Retrieve — a run rejected before anything was persisted has no run directory.
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();

        // Capture
        recorder.EnterIfRunStarted(runId, RunPhase.Failed);

        // Assert
        Assert.IsFalse(Directory.Exists(store.RunDirectory(runId)), "a terminal mark must not create a run tree.");
    }

    [TestMethod]
    public void EnterIfRunStarted_RunTreeExists_RecordsThePhase()
    {
        // Retrieve
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();
        recorder.Enter(runId, RunPhase.Acting);

        // Capture
        recorder.EnterIfRunStarted(runId, RunPhase.Stopped);

        // Assert
        CollectionAssert.AreEqual(
            new[] { RunPhase.Acting, RunPhase.Stopped },
            store.TryReadProgress(runId)?.History.Select(m => m.Phase).ToArray());
    }

    [TestMethod]
    public void OwnerWait_BeginThenEnd_AnnotatesTheCurrentPhaseAndAccumulates()
    {
        // Retrieve
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();
        recorder.Enter(runId, RunPhase.Acting);
        var since = Start.AddSeconds(10);

        // Capture
        recorder.BeginOwnerWait(runId, since, since.AddMinutes(30));
        var waiting = store.TryReadProgress(runId);
        recorder.EndOwnerWait(runId, TimeSpan.FromMinutes(6));
        recorder.BeginOwnerWait(runId, since.AddMinutes(7), since.AddMinutes(37));
        recorder.EndOwnerWait(runId, TimeSpan.FromMinutes(2));
        var after = store.TryReadProgress(runId);

        // Assert
        Assert.IsNotNull(waiting);
        Assert.AreEqual(RunPhase.Acting, waiting.Phase);
        Assert.AreEqual(1, waiting.History.Count, "a wait is not a stage of its own.");
        Assert.AreEqual(since, waiting.AwaitingAnswerSince);
        Assert.AreEqual(since.AddMinutes(30), waiting.AnswerDeadline);
        Assert.IsNull(waiting.OwnerWaitMs);
        Assert.IsNotNull(after);
        Assert.AreEqual((long)TimeSpan.FromMinutes(8).TotalMilliseconds, after.OwnerWaitMs);
        Assert.IsNull(after.AwaitingAnswerSince);
        Assert.IsNull(after.AnswerDeadline);
    }

    [TestMethod]
    public void OwnerWait_LaterStages_KeepTheTotal_TerminalClearsAnOpenWait()
    {
        // Retrieve
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();
        recorder.Enter(runId, RunPhase.Acting);
        recorder.BeginOwnerWait(runId, Start, Start.AddMinutes(30));
        recorder.EndOwnerWait(runId, TimeSpan.FromMinutes(3));
        recorder.Enter(runId, RunPhase.Critic);
        var critic = store.TryReadProgress(runId);
        recorder.BeginOwnerWait(runId, Start.AddMinutes(4), Start.AddMinutes(34));

        // Capture
        recorder.Enter(runId, RunPhase.Stopped);

        // Assert
        Assert.AreEqual((long)TimeSpan.FromMinutes(3).TotalMilliseconds, critic?.OwnerWaitMs);
        var stopped = store.TryReadProgress(runId);
        Assert.IsNotNull(stopped);
        Assert.AreEqual(RunPhase.Stopped, stopped.Phase);
        Assert.IsNull(stopped.AwaitingAnswerSince, "a finished run is not waiting for anyone.");
        Assert.IsNull(stopped.AnswerDeadline);
    }

    [TestMethod]
    public void OwnerWait_BeforeAnyStage_WritesNothing()
    {
        // Retrieve
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();

        // Capture
        recorder.BeginOwnerWait(runId, Start, Start.AddMinutes(30));

        // Assert
        Assert.IsFalse(Directory.Exists(store.RunDirectory(runId)), "a wait annotates a recorded stage; it never starts a document.");
    }

    [TestMethod]
    public void OwnerWait_ProgressJson_OmitsAbsentWaitFields()
    {
        // Retrieve
        var store = new RunStore(_root);
        var recorder = new RunPhaseRecorder(store, new TestClock(Start), new CapturingLogger());
        var runId = Ulid.New();

        // Capture
        recorder.Enter(runId, RunPhase.Acting);

        // Assert
        var json = File.ReadAllText(Path.Combine(store.RunDirectory(runId), "progress.json"));
        Assert.IsFalse(json.Contains("ownerWaitMs", StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("awaitingAnswerSince", StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("answerDeadline", StringComparison.Ordinal));
    }

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class ThrowingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("clock unavailable");
    }

    private sealed class CapturingLogger : ILogger<RunPhaseRecorder>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
