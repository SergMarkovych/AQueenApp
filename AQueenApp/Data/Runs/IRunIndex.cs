using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Data.Runs
{
    // Stop-reason strings persisted to a run's Error field by MarkStopped, shared
    // by the write site (RunExecutionService) and the resume read site
    // (RunResumptionService) so the resumable predicate cannot drift from the value
    // the executor records.
    public static class RunInterruption
    {
        // Host shutdown / hard kill: the run is resumable on next startup.
        public const string InterruptedReason = "Interrupted";

        // Owner /control stop: deliberate, not resumable.
        public const string StoppedReason = "Stopped";

        // AB#828: a run found Running at startup that the resumption scan did not
        // re-enqueue: no executor will ever finish it, so it is closed as Failed.
        public const string NotResumableReason = "Interrupted (not resumable)";

        // AB#754/#828: as NotResumableReason, but the run's ledger failed its HMAC chain
        // check or could not be read, so neither a resume nor its outcome.json is trusted.
        public const string LedgerFailedReason = "Ledger failed verification (not resumable)";

        // AB#888: the run's ledger is signed in the legacy format (before AB#888), which does not
        // bind it to the run, so it is readable but no resume or outcome is trusted on it.
        public const string LedgerLegacyUnboundReason = "Ledger signed before run binding, legacy-unbound (not resumable)";

        // AB#849: the run's signed journal.jsonl failed verification (a forged, edited, reordered,
        // duplicated or foreign line, or a journal written before signing), so nothing of it is
        // replayed and the run is not resumed.
        public const string JournalFailedReason = "Journal failed verification (not resumable)";

        // AB#852: the run was cancelled while its claude CLI delegate ran, and the delegate
        // could not put the sandbox's protected files back, so the sandbox is not resumed.
        public const string DelegateRestoreFailedReason = "Delegate restore failed on cancellation (not resumable)";

        // AB#828: a governed run with a Success outcome.json but an empty ledger. A real
        // run can end with no ledger entries, but never successfully, so it is not trusted.
        // AB#832: also any run whose outcome.json.sig is missing or does not verify.
        public const string OutcomeUnbackedReason = "Outcome not backed by ledger (not resumable)";

        // AB#838: a run still Pending at startup that was queued longer ago than
        // RunResumption:PendingRequeueWindow: closed as Failed instead of re-enqueued.
        public const string StalePendingReason = "stale_pending_on_restart";

        // ADR-0021 D3: a Paused run nobody answered before its pause expired. Stopped, not
        // Failed: the run did not go wrong, the owner never came back to it.
        public const string PauseExpiredReason = "PauseExpired";

        // ADR-0022 Phase 4: a Live run's clarify round got no answer in time. Stopped, not
        // Failed or refused: no answer was guessed and the run may be submitted again.
        public const string ClarifyTimedOutReason = "clarify_timeout";

        // AB#866: as ClarifyTimedOutReason, but the question never reached the owner (Comms
        // unreachable), so the owner had no chance to answer it.
        public const string ClarifyUndeliverableReason = "clarify_undeliverable";

        // AB#882: a run resumed more than RunResumption:MaxResumes times is failed instead of
        // driven again, since each resume can replay a step's model call the budget never saw.
        public static string ResumeLimitReason(int maxResumes)
            => $"The run was restarted too many times ({maxResumes}); stopped to protect the budget.";

        // A run is live while it may still be driven: Pending, Running, or Stopped by a
        // host shutdown (RunResumptionService re-queues those). Every other status is final.
        public static bool IsLive(RunStatus status, string error)
            => status is RunStatus.Pending or RunStatus.Running
                || (status == RunStatus.Stopped && string.Equals(error, InterruptedReason, StringComparison.Ordinal));

        // ADR-0021 D3: a run that has not ended: live, or Paused. A Paused run is not live —
        // the executor's claim refuses it, so a stray enqueue never re-parks it — but it is
        // still the owner's open business (listed as active, stoppable, answerable).
        public static bool IsUnfinished(RunStatus status, string error)
            => status == RunStatus.Paused || IsLive(status, error);
    }

    internal static class RunIndexTransitions
    {
        // A compare-and-swap may only be conditioned on a status that is not final.
        // Stopped stands for its live form only: Stopped with the "Interrupted" reason.
        public static void EnsureExpectable(RunStatus expected)
        {
            if (expected is not (RunStatus.Pending or RunStatus.Running or RunStatus.Stopped or RunStatus.Paused))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(expected), expected, "A transition can only be conditioned on Pending, Running, Paused or interrupted Stopped.");
            }
        }

        public static bool Matches(RunStatus expected, RunStatus status, string error)
            => expected == RunStatus.Stopped
                ? RunInterruption.IsLive(status, error) && status == RunStatus.Stopped
                : status == expected;

        // AB#824: the stop reason Complete records, from the outcome's stop condition: a contract
        // limit names its reason; a success, or any other stop condition, records none (the
        // outcome itself says why).
        public static RunStopReason? StopReasonOf(Outcome outcome)
            => outcome.Result == OutcomeResult.Success
                ? null
                : outcome.FailureHandling?.StopCondition switch
                {
                    StopCondition.CostBudgetExceeded => RunStopReason.BudgetCost,
                    StopCondition.MaxStepsExceeded => RunStopReason.BudgetSteps,
                    StopCondition.TokenBudgetExceeded => RunStopReason.BudgetTokens,
                    StopCondition.TimeoutExceeded => RunStopReason.Timeout,
                    _ => null,
                };
    }

    // Mutable in-flight state of a single run. Outcome / Error are populated
    // when the run reaches a terminal state.
    public sealed class RunRecord
    {
        public required string RunId { get; init; }

        public required string Goal { get; init; }

        public required string WorkingDir { get; init; }

        public required DateTimeOffset CreatedAt { get; init; }

        public RunStatus Status { get; set; }

        public Outcome Outcome { get; set; }

        public string Error { get; set; }

        // AB#824: why the run stopped or failed; null while it has not ended, and on rows
        // recorded before the reason was stored (unknown).
        public RunStopReason? StopReason { get; set; }

        // AB#813: when the run reached a terminal state; null while Pending / Running.
        public DateTimeOffset? CompletedAt { get; set; }

        // ADR-0011: the domain selected for this run, threaded to the Planner.
        // Null for domain-agnostic runs.
        public DomainContext Domain { get; init; }

        // AB#555: which orchestrator executes this run. Defaults to Governed so
        // pre-existing rows (column added later) read back as the governed path.
        public RunMode Mode { get; init; }

        // AB#744: the inbound Comms channel the run was started from. Null for runs
        // not started via the inbox, and for pre-existing rows (column added later)
        // — resume falls back to reverse-mapping WorkingDir in those cases.
        public string ChannelId { get; init; }

        // AB#821: the project the run was started for; null when started without one.
        // Settable because archiving a project pins its folder-attributed runs to it.
        public string ProjectId { get; set; }

        // AB#836: where the run was started from; null for rows created before it was recorded.
        public RunSource? Source { get; init; }

        // AB#857: the client's Idempotency-Key the run was started with; null without one.
        public string IdempotencyKey { get; init; }

        // AB#857: the run this one follows up on; null for a run started on its own.
        public string FollowsRunId { get; init; }

        // ADR-0025: what the owner asked the run to do; FixBug for rows created before it was recorded.
        public TaskKind Kind { get; init; }

        // ADR-0021 D3: what the run paused on; set only while it is Paused.
        public RunPause Pause { get; set; }

        // ADR-0021 D3: when the owner's answer last moved the run Paused -> Pending. Its
        // age since then, not since CreatedAt, is what makes a Pending run stale.
        public DateTimeOffset? ResumedAt { get; set; }

        // AB#839: the run's acceptance verdict as last recorded (RecordAcceptance); null when no
        // decision was recorded for it.
        public RunAcceptanceSummary Acceptance { get; set; }

        // ADR-0025 Ship: the owner's Keep or Discard of the finished run; null until then.
        public RunShip Ship { get; set; }

        // AB#882: how many resumes the run index has counted for the run (TryCountResume).
        public int ResumeCount { get; set; }

        // The moment the run last asked for an executor: its creation, or its latest resume.
        public DateTimeOffset QueuedAt => ResumedAt is { } resumed && resumed > CreatedAt ? resumed : CreatedAt;
    }

    // ADR-0025 Ship: what the owner did with a finished run's changes. Branch, BaseBranch and
    // Commit are Keep's (the task branch, the branch the folder was on before it, the commit);
    // a Discard of a kept run keeps them for history. A Discard of a run never kept has none.
    public sealed record RunShip(ShipState State, string Branch, string BaseBranch, string Commit, DateTimeOffset ShippedAt);

    // ADR-0021 D3: a Paused run's open question. Step is the IdeAnt step whose ask_owner
    // activity the owner's answer is journaled under; Fingerprint is the working tree at the
    // pause (null when it could not be taken, which refuses every resume).
    public sealed record RunPause(int Step, string Question, DateTimeOffset PausedAt, DateTimeOffset ExpiresAt, string Fingerprint)
    {
        // The pause TTL of a run not started for a project, or of a project without one.
        public static readonly TimeSpan DefaultTtl = TimeSpan.FromDays(7);

        public const int MaxTtlDays = 365;

        public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;
    }

    // The run index: a queryable record of every run and its status. Phase D
    // ships an in-memory implementation; Phase E swaps it for an EF-backed one
    // (the hybrid-persistence decision — EF for the index, JSONL for ledgers).
    public interface IRunIndex
    {
        // Creates a new run record (status Pending) with a freshly generated id.
        // ADR-0021 D2: with an inboxMessageId, the message's Goal receipt is written in the
        // same transaction as the run, so a replayed /goal cannot start a second run; a
        // message that already has a receipt throws DuplicateInboundMessageException and
        // creates no run. AB#857: an idempotencyKey another run already holds throws
        // DuplicateIdempotencyKeyException and creates no run (a unique index, so two
        // concurrent registrations with one key cannot both commit).
        RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, RunMode mode = RunMode.Governed, string projectId = null, RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, TaskKind kind = TaskKind.FixBug);

        // AB#857: the run registered with this Idempotency-Key, or null.
        RunRecord FindByIdempotencyKey(string idempotencyKey);

        // Returns the record, or null if no run has that id.
        RunRecord Get(string runId);

        // All run records, most-recent-first.
        IReadOnlyList<RunRecord> GetAll();

        // AB#827/#828: every transition below is one status-conditioned update and
        // returns false when the row was not in a state it may move from (another writer
        // got there first, or the run is unknown). A final status is never overwritten.

        // The executor's claim: a live run (IsLive) becomes Running.
        bool MarkRunning(string runId);

        // AB#824: the stop reason is derived from the outcome (RunIndexTransitions.StopReasonOf).
        bool Complete(string runId, Outcome outcome);

        // expected null: from any live status; otherwise only from exactly that
        // status, which must be Pending, Running, Paused or Stopped — Stopped matching only
        // an interrupted (still live) run, never a final one. Only an explicit Paused
        // expectation moves a Paused run. AB#824: stopReason is recorded beside error and is
        // required, so no fail is written without one.
        bool Fail(string runId, string error, RunStopReason stopReason, RunStatus? expected = null);

        // A run that was cancelled (owner /control stop or host shutdown) did not fail —
        // record it as Stopped, not Failed, so run history stays honest. reason is the
        // free-text cause (e.g. "Stopped" / "Interrupted"), kept as Error. stopReason and
        // expected as for Fail.
        bool MarkStopped(string runId, string reason, RunStopReason stopReason, RunStatus? expected = null);

        // ADR-0021 D3: a Running run whose owner question timed out becomes Paused with
        // `pause`. It writes no end time: a pause is not an end.
        bool MarkPaused(string runId, RunPause pause);

        // ADR-0021 D3: a Paused run whose answer is journaled goes back to Pending (the pause
        // is cleared, ResumedAt is stamped), ready to be enqueued for journal replay.
        bool ResumePaused(string runId);

        // AB#882: counts one more resume of the run, in one conditioned update, unless it has
        // already been resumed maxResumes times. False when the cap is reached (the count is
        // left at the cap) or the run is unknown; the caller then fails the run, never queues it.
        bool TryCountResume(string runId, int maxResumes);

        // AB#839: stores the run's acceptance summary whatever the run's status (a decision is
        // written while the run is Running); null clears it. False for an unknown run, and,
        // with onlyIfUnrecorded, for a run that already has a summary (left as it is).
        bool RecordAcceptance(string runId, RunAcceptanceSummary summary, bool onlyIfUnrecorded = false);

        // ADR-0025 Ship: stores `ship` on the run only while its current ship state is
        // `expected` (null: not shipped yet), so two Keeps cannot both record. False for an
        // unknown run and for a lost compare.
        bool RecordShip(string runId, RunShip ship, ShipState? expected);
    }
}
