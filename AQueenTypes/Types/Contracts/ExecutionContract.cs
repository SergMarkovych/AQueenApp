using System.Text.Json;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Time;

namespace AQueen.Types.Contracts;

// Sealed once createdAt; never mutated. A replan produces a new contract with ParentContractId set.
// See docs/03-execution-truth.md §3 and §3.9 (invariants).
public sealed record ExecutionContract(
    Ulid ContractId,
    Ulid RunId,
    Ulid TaskId,
    Ulid? ParentContractId,
    string Goal,
    EnvironmentSpec Environment,
    IReadOnlyList<SuccessCriterion> SuccessCriteria,
    IReadOnlyList<FailureCondition> FailureConditions,
    IReadOnlyList<VerificationRule> VerificationRules,
    IReadOnlyList<ActionDescriptor> AllowedActions,
    IReadOnlyList<ForbiddenAction> ForbiddenActions,
    JsonElement ObservationSchema,
    int MaxSteps,
    Duration Timeout,
    int TokenBudget,
    Money CostBudget,
    AutonomyLevel AutonomyLevel,
    string RuntimePolicyRef,
    string TracePolicyRef,
    string ModelProfileRef,
    DateTimeOffset CreatedAt,
    DateTimeOffset SealedAt,
    DateTimeOffset ExpiresAt,
    DomainContext? Domain = null,
    RiskClass RiskClass = RiskClass.Low,
    bool EvidenceRequired = false,
    string SchemaVersion = "1.0",
    int RepetitionsK = 4,
    CheckpointPolicy? CheckpointPolicy = null,
    HumanGatePolicy? HumanGatePolicy = null,
    IReadOnlyList<ActionKind>? IdempotencyRequiredFor = null,
    ProgressGuard? ProgressGuard = null)
{
    // AB#749 single redaction seam: the criteria the PRODUCER may see — the
    // falsifiable targets it works toward. Holdout criteria are withheld here so
    // the producer cannot reward-hack a target it never sees; the Critic still
    // evaluates the full SuccessCriteria set. Filter lives ONLY here — every
    // producer-facing boundary calls this rather than re-implementing the filter.
    public IReadOnlyList<SuccessCriterion> ProducerVisibleCriteria()
        => SuccessCriteria.Where(c => !c.Holdout).ToList();
}
