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
    // AB#812: the dispatcher owns the two phases that sit outside the orchestrators —
    // Memory (governed only) and Finished (once the run's outcome is final). The
    // recorder is resolved from the same per-run scope the orchestrator records into.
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
                    var outcome = await scope.GetRequiredService<Queen>()
                        .RunAsync(runId, goal, workingDir, domain, ct).ConfigureAwait(false);

                    // WHY governed-only: A-prime is the baseline boundary and must not
                    // write learned memory (its results must stay uncontaminated by the
                    // governed path's accumulated knowledge).
                    var phaseRecorder = scope.GetRequiredService<IRunPhaseRecorder>();
                    phaseRecorder.Enter(runId, RunPhase.Memory);
                    await RecordMemoryAsync(scope.GetRequiredService<IMemoryWriter>(), runId, goal, outcome, ct)
                        .ConfigureAwait(false);
                    phaseRecorder.Enter(runId, RunPhase.Finished);
                    return outcome;
                }

                case RunMode.APrime:
                {
                    var outcome = await scope.GetRequiredService<BaselineRunner>()
                        .RunAsync(runId, goal, workingDir, ct).ConfigureAwait(false);
                    scope.GetRequiredService<IRunPhaseRecorder>().Enter(runId, RunPhase.Finished);
                    return outcome;
                }

                default:
                    throw new NotSupportedException(
                        $"RunMode '{mode}' has no orchestrator (the naked path A is AB#527; an out-of-range value indicates data corruption).");
            }
        }

        internal async Task RecordMemoryAsync(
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
            var content = JsonSerializer.SerializeToElement(
                new
                {
                    result = outcome.Result.ToString(),
                    criticVerdict = outcome.CriticVerdict.ToString(),
                    totalSteps = outcome.TotalSteps,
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
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex,
                    "Post-verify memory write failed for run {RunId} (task {TaskId}); the run outcome is unaffected.",
                    runId, outcome.TaskId);
            }
        }
    }
}
