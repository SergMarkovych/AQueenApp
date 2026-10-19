using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#812: records the pipeline stage a run has just entered so the UI can show
// where a live run is. Observational only — an implementation must never fail or
// alter the run it is recording.
public interface IRunPhaseRecorder
{
    void Enter(Ulid runId, RunPhase phase);
}
