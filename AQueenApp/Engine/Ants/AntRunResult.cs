using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Ants;

// What an Execution Ant produces: the run-level result, stats, and the
// in-memory ledger. The Queen adds the Critic verdict on top to assemble
// the final Outcome — the Ant cannot fill critic fields because the Critic
// runs after the Ant finishes.
public sealed record AntRunResult(
    OutcomeResult Result,
    int TotalSteps,
    int TotalDurationMs,
    ModelUsage TotalUsage,
    IReadOnlyList<CriterionResult> SuccessCriteria,
    IReadOnlyList<ExecutionLedgerEntry> Ledger,
    FailureHandling? FailureHandling,
    // AB#546: true when this Success was produced by the last-resort claude-cli
    // escalation re-verifying after the local model walled. Default false keeps the
    // pure-spine path's results byte-identical. Full audit/metrics is AB#547.
    bool Escalated = false,
    // AB#570: durable audit of the delegation (cost/turns/diff); set by TryEscalateAsync
    // whenever escalation was attempted, null otherwise.
    EscalationInfo? Escalation = null,
    // AB#529: true when saga compensation rolled the working dir back to its
    // before-images because a failure condition triggered. Default false keeps
    // every non-compensating result byte-identical.
    bool CompensationApplied = false,
    // Longest run of consecutive non-advancing steps (ProgressTracker), recorded in
    // shadow mode. Null for ants that do not track progress.
    int? MaxNonAdvancingStreak = null,
    // The StopCondition the loop ended on when the terminal re-verify promoted the run
    // to Success. Null when the run was not promoted.
    StopCondition? PromotedFrom = null,
    // Spec 08 §4 claim-then-stall signal: whether the model's last turn before a
    // non-success stop was a completion claim (a well-formed turn with no tool call).
    // Null when the run succeeded.
    bool? ClaimedDoneBeforeStop = null,
    // ADR-0021 D3: set when the loop stopped on AwaitingInputTimedOut — the run is paused
    // on this step's owner question, not ended. Null for every other result.
    AntPause? Pause = null);

// ADR-0021 D3: the step whose ask_owner question timed out, and the question. The owner's
// answer is journaled as that step's ask_owner activity, which a resume replays.
public sealed record AntPause(int Step, string Question);
