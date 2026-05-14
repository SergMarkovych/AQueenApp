using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.Types.Ledger;

// Appended as the final ledger entry on unsuccessful runs.
// See docs/03-execution-truth.md §6.
public sealed record FailureHandling(
    StopCondition StopCondition,
    Observation CapturedObservedState,
    IReadOnlyList<AgentAction> LastActions,
    Verification? VerificationFailure,
    string EnvironmentSnapshotRef,
    IReadOnlyList<Ulid> LedgerRefs,
    string EscalationTarget,
    bool HealerCandidate);
