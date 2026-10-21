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

        // Single-awaiter fallback for the solo case (AB#451). When the owner's
        // /answer can't be correlated to a RunId (AskOwner's question goes out via a
        // one-way NotifyAsync, so the inbound message carries no matching thread id),
        // resolve the lone parked run if — and only if — EXACTLY ONE run is awaiting
        // input. Returns true and completes that run's await with `answer`; returns
        // false (and resolves nothing) when zero or more-than-one runs are awaiting,
        // because the answer can't be attributed unambiguously. Out of scope here:
        // multi-run per-run-topic addressing, which is the tracked follow-up.
        bool TryResolveSingle(string answer);

        // AB#840: the single-awaiter fallback scoped to the runs `inScope` accepts (the
        // inbox consumer passes "bound to the answer's channel"). An unscoped fallback
        // let an answer in one project's chat resolve another project's lone awaiter.
        // Resolves only when EXACTLY ONE in-scope run is awaiting, as one atomic step.
        // runId is the run resolved (null otherwise); awaitingRunIds lists the in-scope
        // runs that were awaiting, so the caller can tell "none" from "several".
        // Default resolves nothing, so an awaiter that does not support scoping never
        // resolves an answer across channels.
        bool TryResolveSingle(string answer, Func<string, bool> inScope, out string runId, out IReadOnlyList<string> awaitingRunIds)
        {
            runId = null;
            awaitingRunIds = [];
            return false;
        }
    }
}
