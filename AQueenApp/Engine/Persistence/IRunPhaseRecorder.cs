using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#812: records the pipeline stage a run has just entered so the UI can show
// where a live run is. Observational only — an implementation must never fail or
// alter the run it is recording.
public interface IRunPhaseRecorder
{
    void Enter(Ulid runId, RunPhase phase);

    // Records the phase only when the run already has a run tree. Used for the
    // terminal Stopped / Failed marks on a thrown run, so a contract rejected before
    // anything was persisted still leaves no run tree behind.
    void EnterIfRunStarted(Ulid runId, RunPhase phase);
}
