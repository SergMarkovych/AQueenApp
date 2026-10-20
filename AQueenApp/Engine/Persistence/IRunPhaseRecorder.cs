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

    // AB#827/#828: records a terminal phase for a run no executor is driving (stopped
    // while it waited, or closed at startup), appended to the history already on disk
    // so the stages it walked before are kept. Only when the run has a run tree.
    void AppendIfRunStarted(Ulid runId, RunPhase phase);

    // AB#837: the run is parked on the owner's answer from `since`; the wait times out
    // at `deadline`. Annotates the current phase; never records a new one.
    void BeginOwnerWait(Ulid runId, DateTimeOffset since, DateTimeOffset deadline);

    // AB#837: the owner wait begun above ended (answered, timed out or cancelled) after
    // `waited`, which is added to the drive's total owner-wait time.
    void EndOwnerWait(Ulid runId, TimeSpan waited);
}
