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
// Stored at runs/<runId>/progress.json, replaced whole on each stage entry.
public sealed record RunProgress(
    string RunId,
    RunPhase Phase,
    DateTimeOffset PhaseStartedAt,
    IReadOnlyList<RunPhaseMark> History);

public sealed record RunPhaseMark(
    RunPhase Phase,
    DateTimeOffset StartedAt);
