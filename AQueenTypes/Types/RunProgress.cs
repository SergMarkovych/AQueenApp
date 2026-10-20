using AQueen.Types.Enums;

namespace AQueen.Types;

// AB#812: which pipeline stage a run is in. Phase is the stage currently running;
// History is every stage entered so far, in order, so a reader can draw completed /
// active / pending lanes with per-stage durations.
//
// A governed run's Planning mark is taken after the contract is planned and
// validated (both synchronous), so a rejected contract leaves no run tree. Its
// StartedAt therefore trails the true start of planning by the few milliseconds
// Plan + Validate take.
//
// AB#837: OwnerWaitMs is the time this drive spent on owner waits that have ended
// (not charged to the time limit). While the run is parked on a question,
// AwaitingAnswerSince is when that wait began and AnswerDeadline is when it times out.
// All three are null (omitted) when not applicable.
//
// Stored at runs/<runId>/progress.json, replaced whole on each stage entry.
public sealed record RunProgress(
    string RunId,
    RunPhase Phase,
    DateTimeOffset PhaseStartedAt,
    IReadOnlyList<RunPhaseMark> History,
    long? OwnerWaitMs = null,
    DateTimeOffset? AwaitingAnswerSince = null,
    DateTimeOffset? AnswerDeadline = null);

public sealed record RunPhaseMark(
    RunPhase Phase,
    DateTimeOffset StartedAt);
