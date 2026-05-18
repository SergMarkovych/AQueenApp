using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;

namespace AQueen.Types;

// outcome.json is canon; outcome.md is a deterministic rendering of this record.
// See docs/03-execution-truth.md §7.
public sealed record Outcome(
    Ulid RunId,
    Ulid ContractId,
    Ulid TaskId,
    OutcomeResult Result,
    int TotalSteps,
    int TotalDurationMs,
    ModelUsage TotalUsage,
    IReadOnlyList<CriterionResult> SuccessCriteria,
    CriticVerdict CriticVerdict,
    string CriticNotes,
    FailureHandling? FailureHandling,
    SemanticGrade? SemanticGrade = null,
    string? SemanticGradeNotes = null);
