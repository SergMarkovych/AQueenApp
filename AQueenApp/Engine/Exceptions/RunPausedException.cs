namespace AQueen.App.Engine.Exceptions;

// ADR-0021 D3: the Queen's pause result. The Ant stopped on an owner question that timed
// out, so the run has not ended: no Critic, grading, outcome.json or acceptance record.
// It travels as an exception so IRunModeDispatcher keeps returning only real outcomes;
// RunExecutionService turns it into the Paused status. Never a failure.
public sealed class RunPausedException(int step, string question)
    : Exception($"The run paused at step {step} waiting for the owner's answer.")
{
    public int Step { get; } = step;

    public string Question { get; } = question ?? string.Empty;
}
