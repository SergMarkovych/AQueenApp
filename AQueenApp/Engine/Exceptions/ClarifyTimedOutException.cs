namespace AQueen.App.Engine.Exceptions;

// ADR-0022 §1 (Live): nobody answered a clarify round in time, or it could not be delivered.
// A safe-pause, not a refusal: RunExecutionService records the run Stopped with
// RunInterruption.ClarifyTimedOutReason (AB#866: ClarifyUndeliverableReason when Undelivered)
// and no answer is ever guessed.
public sealed class ClarifyTimedOutException(int round, Exception inner, bool undelivered = false)
    : Exception(
        undelivered
            ? $"Clarify round {round} could not be delivered to the owner; the run stopped without guessing an answer."
            : $"No answer to clarify round {round} arrived in time; the run stopped without guessing one.",
        inner)
{
    public int Round { get; } = round;

    // True when the question never reached the owner (Comms unreachable), not merely unanswered.
    public bool Undelivered { get; } = undelivered;
}
