using System.Text.Json;
using AQueen.App.Engine.Baseline;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // AB#555: routes a run to its orchestrator. Governed -> the full Queen
    // pipeline. APrime -> the AB#554 ungoverned BaselineRunner. Both are resolved
    // from the supplied per-run scope. An unrecognized mode (e.g. a future naked
    // value, AB#527) fails loud BEFORE any execution rather than silently behaving
    // as Governed.
    //
    // AB#720: a Governed run records a post-verify MemoryEvent off its Outcome.
    //
    // AB#812: the dispatcher owns the phases that sit outside the orchestrators —
    // Memory (governed only), Finished (an outcome was produced), and the terminal
    // marks for a run that throws instead: Stopped on cancellation, Failed on anything
    // else. The exception always propagates unchanged; recording a terminal mark can
    // never replace it. The recorder is resolved from the same per-run scope the
    // orchestrator records into.
    public sealed class RunModeDispatcher(ILogger<RunModeDispatcher> logger) : IRunModeDispatcher
    {
        private const int MaxRecordedFailedCriteria = 10;

        public async Task<Outcome> DispatchAsync(
            RunMode mode,
            Ulid runId,
            string goal,
            string workingDir,
            DomainContext domain,
            IServiceProvider scope,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(scope);

            switch (mode)
            {
                case RunMode.Governed:
                {
                    var phaseRecorder = scope.GetRequiredService<IRunPhaseRecorder>();
                    return await RecordTerminalOnThrowAsync(phaseRecorder, runId, async () =>
                    {
                        var outcome = await scope.GetRequiredService<Queen>()
                            .RunAsync(runId, goal, workingDir, domain, ct).ConfigureAwait(false);

                        // WHY governed-only: A-prime is the baseline boundary and must not
                        // write learned memory (its results must stay uncontaminated by the
                        // governed path's accumulated knowledge).
                        phaseRecorder.Enter(runId, RunPhase.Memory);
                        var writeFailure = await RecordMemoryAsync(
                            scope.GetRequiredService<IMemoryWriter>(), runId, goal, outcome, ct).ConfigureAwait(false);
                        if (writeFailure is not null)
                        {
                            var amended = outcome with { MemoryWriteFailure = writeFailure };
                            if (await PersistMemoryWriteFailureAsync(scope, amended, ct).ConfigureAwait(false))
                            {
                                outcome = amended;
                            }
                        }
                        phaseRecorder.Enter(runId, RunPhase.Finished);
                        return outcome;
                    }, ct).ConfigureAwait(false);
                }

                case RunMode.APrime:
                {
                    var phaseRecorder = scope.GetRequiredService<IRunPhaseRecorder>();
                    return await RecordTerminalOnThrowAsync(phaseRecorder, runId, async () =>
                    {
                        var outcome = await scope.GetRequiredService<BaselineRunner>()
                            .RunAsync(runId, goal, workingDir, ct).ConfigureAwait(false);
                        phaseRecorder.Enter(runId, RunPhase.Finished);
                        return outcome;
                    }, ct).ConfigureAwait(false);
                }

                default:
                    throw new NotSupportedException(
                        $"RunMode '{mode}' has no orchestrator (the naked path A is AB#527; an out-of-range value indicates data corruption).");
            }
        }

        // A run that throws gets a terminal mark before the exception continues. The mark
        // is only written when the run already has a run tree (EnterIfRunStarted), so a
        // contract rejected at the validate_before_execute gate still leaves none.
        //
        // Stopped means the RUN's token was cancelled — the same test RunExecutionService
        // uses to mark the run Stopped. Any other OperationCanceledException (e.g. a model
        // HttpClient timeout surfacing as TaskCanceledException) is a failure there, so it
        // is a failure here too.
        private async Task<Outcome> RecordTerminalOnThrowAsync(
            IRunPhaseRecorder phaseRecorder, Ulid runId, Func<Task<Outcome>> run, CancellationToken ct)
        {
            try
            {
                return await run().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                RecordTerminal(phaseRecorder, runId, RunPhase.Stopped);
                throw;
            }
            catch (Exception)
            {
                RecordTerminal(phaseRecorder, runId, RunPhase.Failed);
                throw;
            }
        }

        // Broad catch on purpose: this runs while another exception is propagating, and
        // a recorder implementation that throws must not replace the run's own failure.
        private void RecordTerminal(IRunPhaseRecorder phaseRecorder, Ulid runId, RunPhase phase)
        {
            try
            {
                phaseRecorder.EnterIfRunStarted(runId, phase);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Recording terminal phase {Phase} for run {RunId} failed; the run's own exception is unaffected.",
                    phase, runId);
            }
        }

        // AB#775: the write runs after the Critic verdict, so its failure is recorded on
        // outcome.json as a post-verdict fact and never moves the verdict. False when the
        // rewrite failed, so the caller keeps the outcome that matches the canon on disk.
        private async Task<bool> PersistMemoryWriteFailureAsync(IServiceProvider scope, Outcome outcome, CancellationToken ct)
        {
            try
            {
                await scope.GetRequiredService<RunStore>().WriteOutcomeAsync(outcome, ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex,
                    "Recording the memory-write failure on outcome.json failed for run {RunId}; the run outcome is unaffected.",
                    outcome.RunId);
                return false;
            }
        }

        // Returns the exception type of a failed write, or null when the write succeeded.
        internal async Task<string?> RecordMemoryAsync(
            IMemoryWriter writer,
            Ulid runId,
            string goal,
            Outcome outcome,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(outcome);

            var kind = outcome.Result == OutcomeResult.Success
                ? MemoryEventKind.Decision
                : MemoryEventKind.Failure;

            // Conflict key = the goal (the stable task identity across runs): re-running
            // the same goal to a different decision surfaces a contradiction. TaskId is
            // minted per-run (Planner) so it can NEVER collide — it would make conflict
            // detection dead code. The writer trims/normalizes the subject.

            // WHY CriticNotes is excluded: it is LLM-authored free text shaped by the run's
            // own content, so storing it would open an agent -> critic notes -> memory ->
            // future run's prompt injection channel. Criterion ids and StopCondition are
            // machine-generated and carry the actionable signal at no injection risk.
            //
            // The three original fields stay FIRST and failedCriteria is capped: the recall
            // renderer truncates content at 500 chars (AB#771), so an unbounded criteria
            // list would push the useful fields past the cut.
            //
            // AB#774: memoryUnavailable tags a verdict the memory outage lifted, so recall
            // can tell infrastructure-driven Concerns from task learning. It is the exception
            // TYPE only (machine-generated), and absent when memory was available.
            var content = JsonSerializer.SerializeToElement(
                new
                {
                    result = outcome.Result.ToString(),
                    criticVerdict = outcome.CriticVerdict.ToString(),
                    totalSteps = outcome.TotalSteps,
                    memoryUnavailable = outcome.MemoryUnavailableReason,
                    failedCriteria = outcome.SuccessCriteria
                        .Where(c => c.Status == CriterionStatus.Fail)
                        .Select(c => c.CriterionId)
                        .Take(MaxRecordedFailedCriteria)
                        .ToArray(),
                    stopCondition = outcome.FailureHandling?.StopCondition.ToString(),
                },
                AQueenJson.Options);

            // Best-effort: the run's outcome is already durably written by Queen, so a
            // memory-write failure must NOT fail an otherwise-complete run — log and move on.
            try
            {
                var result = await writer.RecordAsync(
                    runId,
                    kind,
                    goal,
                    "post-verify governed outcome",
                    content,
                    ct).ConfigureAwait(false);

                if (result.ConflictsWith.Count > 0)
                {
                    logger.LogWarning(
                        "Governed run {RunId} recorded a decision for goal \"{Goal}\" that conflicts with {Count} prior memory event(s): {Prior}",
                        runId, goal, result.ConflictsWith.Count, string.Join(",", result.ConflictsWith));
                }

                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex,
                    "Post-verify memory write failed for run {RunId} (task {TaskId}); the run outcome is unaffected.",
                    runId, outcome.TaskId);
                return ex.GetType().Name;
            }
        }
    }
}
