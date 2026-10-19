using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging;

namespace AQueen.App.Engine.Persistence;

// AB#812: writes runs/<runId>/progress.json through RunStore on every stage entry.
//
// Lifetime: scoped, one instance per run scope (the Queen / BaselineRunner and the
// dispatcher's Memory/Finished marks resolve the same instance). The history is held
// in memory and the whole document rewritten each time, so a write that fails is
// repaired by the next stage's write instead of being lost from the history. A
// re-driven (resumed) run gets a fresh scope and starts a fresh history, matching
// the stages it actually re-walks.
//
// Best-effort: an IO failure is logged and swallowed — progress is illumination for
// the UI, never something a run may fail on. A write the platform refuses (e.g. a
// reader holding progress.json without FileShare.Delete — see RunStore.WriteProgress)
// drops that one document, not the phase: the next entry rewrites the whole history.
public sealed class RunPhaseRecorder(
    RunStore runStore,
    TimeProvider clock,
    ILogger<RunPhaseRecorder> logger) : IRunPhaseRecorder
{
    private readonly List<RunPhaseMark> _history = [];
    private Ulid? _runId;

    public void Enter(Ulid runId, RunPhase phase)
    {
        if (_runId != runId)
        {
            _history.Clear();
            _runId = runId;
        }

        var startedAt = clock.GetUtcNow();
        _history.Add(new RunPhaseMark(phase, startedAt));

        try
        {
            runStore.WriteProgress(new RunProgress(runId.Value, phase, startedAt, [.. _history]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex,
                "Recording phase {Phase} for run {RunId} failed; the run is unaffected.", phase, runId);
        }
    }

    public void EnterIfRunStarted(Ulid runId, RunPhase phase)
    {
        if (runStore.RunDirectoryExists(runId))
        {
            Enter(runId, phase);
        }
    }
}
