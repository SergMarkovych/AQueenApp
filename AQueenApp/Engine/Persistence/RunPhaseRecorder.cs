using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging;

namespace AQueen.App.Engine.Persistence;

// AB#812: writes runs/<runId>/progress.json through RunStore on every stage entry.
//
// Lifetime: scoped, one instance per run scope (the Queen / BaselineRunner and the
// dispatcher's Memory/terminal marks resolve the same instance). The history is held
// in memory and the whole document rewritten each time, so a non-terminal write that
// fails is repaired by the next stage's write instead of being lost from the history.
// A re-driven (resumed) run gets a fresh scope and starts a fresh history, matching
// the stages it actually re-walks.
//
// Best-effort: any failure is logged and swallowed — progress is illumination for
// the UI, never something a run may fail on. A write the platform refuses (e.g. a
// reader holding progress.json without FileShare.Delete — see RunStore.WriteProgress)
// drops that one document. Nothing is written after a terminal phase (Finished /
// Stopped / Failed), so those are retried briefly before giving up; if every attempt
// fails the file is left on the previous phase.
public sealed class RunPhaseRecorder : IRunPhaseRecorder
{
    private const int TerminalWriteAttempts = 5;
    private static readonly TimeSpan TerminalRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly RunStore _runStore;
    private readonly TimeProvider _clock;
    private readonly ILogger<RunPhaseRecorder> _logger;
    private readonly Action<TimeSpan> _sleep;
    private readonly List<RunPhaseMark> _history = [];
    private Ulid? _runId;

    public RunPhaseRecorder(RunStore runStore, TimeProvider clock, ILogger<RunPhaseRecorder> logger)
        : this(runStore, clock, logger, Thread.Sleep)
    {
    }

    // Test seam: the retry wait between terminal-write attempts.
    internal RunPhaseRecorder(RunStore runStore, TimeProvider clock, ILogger<RunPhaseRecorder> logger, Action<TimeSpan> sleep)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(sleep);
        _runStore = runStore;
        _clock = clock;
        _logger = logger;
        _sleep = sleep;
    }

    // Broad catch on purpose: "recording never fails the run" is the contract, and the
    // Queen calls this directly with no outer catch. Only IO failures are retried (for
    // terminal phases); anything else — or the last failed attempt — is logged here.
    public void Enter(Ulid runId, RunPhase phase)
    {
        try
        {
            EnterCore(runId, phase);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Recording phase {Phase} for run {RunId} failed; the run is unaffected.", phase, runId);
        }
    }

    public void EnterIfRunStarted(Ulid runId, RunPhase phase)
    {
        if (_runStore.RunDirectoryExists(runId))
        {
            Enter(runId, phase);
        }
    }

    public void AppendIfRunStarted(Ulid runId, RunPhase phase)
    {
        try
        {
            if (!_runStore.RunDirectoryExists(runId))
            {
                return;
            }

            if (_runId != runId)
            {
                _history.Clear();
                _history.AddRange(_runStore.TryReadProgress(runId)?.History ?? []);
                _runId = runId;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Reading the recorded phases of run {RunId} failed; the run is unaffected.", runId);
            return;
        }

        Enter(runId, phase);
    }

    private void EnterCore(Ulid runId, RunPhase phase)
    {
        if (_runId != runId)
        {
            _history.Clear();
            _runId = runId;
        }

        var startedAt = _clock.GetUtcNow();
        _history.Add(new RunPhaseMark(phase, startedAt));
        var progress = new RunProgress(runId.Value, phase, startedAt, [.. _history]);
        var attempts = IsTerminal(phase) ? TerminalWriteAttempts : 1;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _runStore.WriteProgress(progress);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < attempts)
            {
                _sleep(TerminalRetryDelay);
            }
        }
    }

    private static bool IsTerminal(RunPhase phase)
        => phase is RunPhase.Finished or RunPhase.Stopped or RunPhase.Failed;
}
