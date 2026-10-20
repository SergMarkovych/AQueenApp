using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Serialization;

namespace AQueen.App.Engine.Persistence;

// AB#770: the single definition of what a governed run's post-verify memory event says
// about its Outcome. RunModeDispatcher writes it and MemoryProvenanceResolver recomputes
// it from the source run's outcome.json, so the writer and the content check cannot drift.
internal static class OutcomeMemoryProjection
{
    internal const string Reason = "post-verify governed outcome";

    private const int MaxRecordedFailedCriteria = 10;

    internal static MemoryEventKind KindFor(Outcome outcome)
        => outcome.Result == OutcomeResult.Success
            ? MemoryEventKind.Decision
            : MemoryEventKind.Failure;

    // WHY CriticNotes is excluded: it is LLM-authored free text shaped by the run's
    // own content, so storing it would open an agent -> critic notes -> memory ->
    // future run's prompt injection channel. Criterion ids and StopCondition are
    // machine-generated and carry the actionable signal at no injection risk.
    //
    // The three original fields stay FIRST and failedCriteria is capped: the recall
    // renderer truncates content at 500 chars (AB#771), so an unbounded criteria
    // list would push the useful fields past the cut.
    internal static JsonElement ContentFor(Outcome outcome)
        => JsonSerializer.SerializeToElement(
            new
            {
                result = outcome.Result.ToString(),
                criticVerdict = outcome.CriticVerdict.ToString(),
                totalSteps = outcome.TotalSteps,

                // AB#774: memoryUnavailable tags a verdict the memory outage lifted, so recall
                // can tell infrastructure-driven Concerns from task learning. It is the exception
                // TYPE only (machine-generated), and absent when memory was available.
                memoryUnavailable = outcome.MemoryUnavailableReason,
                failedCriteria = outcome.SuccessCriteria
                    .Where(c => c.Status == CriterionStatus.Fail)
                    .Select(c => c.CriterionId)
                    .Take(MaxRecordedFailedCriteria)
                    .ToArray(),
                stopCondition = outcome.FailureHandling?.StopCondition.ToString(),
            },
            AQueenJson.Options);
}
