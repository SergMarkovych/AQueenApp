namespace AQueen.App.Engine.Exceptions;

// ADR-0022 §1 (Live): nobody answered a clarify round in time, or it could not be delivered.
// A safe-pause, not a refusal: RunExecutionService records the run Stopped with
// RunInterruption.ClarifyTimedOutReason and no answer is ever guessed.
public sealed class ClarifyTimedOutException(int round, Exception inner)
    : Exception($"No answer to clarify round {round} arrived in time; the run stopped without guessing one.", inner)
{
    public int Round { get; } = round;
}
