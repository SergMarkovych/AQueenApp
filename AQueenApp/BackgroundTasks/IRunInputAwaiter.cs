namespace AQueen.App.BackgroundTasks
{
    // Pause/resume seam for a run that needs human free-text input mid-flight
    // (AB#438). The engine (or any in-run component) calls AwaitAnswerAsync to
    // pause: it sends the question to the owner via Comms and parks on a
    // TaskCompletionSource keyed by RunId. The Comms inbox consumer calls
    // TryResolve when the owner's /answer arrives, completing the parked TCS and
    // resuming the run. Mirrors Comms ApprovalEngine's durable wait/notify, minus
    // durability (an in-process run is already lost on a host restart).
    //
    // Safe-pause is the contract: a timeout or cancellation NEVER yields a guessed
    // answer — AwaitAnswerAsync throws so the caller can record a pause/abort, and
    // the parked TCS is always removed.
    public interface IRunInputAwaiter
    {
        // Sends `question` to the owner, then parks until TryResolve supplies an
        // answer for this runId, the timeout elapses, or `ct` is cancelled.
        // Returns the owner's free-text answer. Throws TimeoutException on timeout
        // and OperationCanceledException on cancellation — never a fabricated
        // answer.
        Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct);

        // Completes the run's pending AwaitAnswerAsync with `answer`. Returns false
        // when no AwaitAnswerAsync is parked for runId (unknown/already-resolved =
        // no-op), true when an awaiter was resolved.
        bool TryResolve(string runId, string answer);
    }
}
