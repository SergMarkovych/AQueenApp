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

        // AB#805: the question a run is currently parked on, for the web UI's
        // "awaiting input" panel. True (with the question) only while an
        // AwaitAnswerAsync for runId is parked and not yet answered; false (question
        // null) once it is resolved, timed out, or cancelled, or for an unknown run.
        bool TryGetPendingQuestion(string runId, out string question);

        // Single-awaiter fallback (AB#451), scoped (AB#840). When the owner's /answer
        // can't be correlated to a RunId, resolve the lone parked run among those
        // `inScope` accepts (the inbox consumer passes "bound to the answer's channel")
        // if — and only if — EXACTLY ONE of them is awaiting, as one atomic step. There
        // is deliberately no unscoped variant: one let an answer in one project's chat
        // resolve another project's lone awaiter. runId is the run resolved (null
        // otherwise); awaitingRunIds lists the in-scope runs that were awaiting, so the
        // caller can tell "none" from "several". Default resolves nothing, so an awaiter
        // that does not implement it never resolves an answer by guessing.
        bool TryResolveSingle(string answer, Func<string, bool> inScope, out string runId, out IReadOnlyList<string> awaitingRunIds)
        {
            runId = null;
            awaitingRunIds = [];
            return false;
        }
    }
}
