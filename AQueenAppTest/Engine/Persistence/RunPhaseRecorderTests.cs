using AQueen.App.Engine.Persistence;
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

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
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
