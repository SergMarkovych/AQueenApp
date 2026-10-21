using AQueen.Types.Contracts;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Deliberation;

// ADR-0022 Phase 3: compiles the goal beside Planner.Plan and records what the compiler
// would have done. Returns nothing on purpose, so the caller has no shadow result to act on.
// Implementations swallow every failure; only cancellation of the run's own token escapes.
public interface IContractCompilerShadow
{
    Task ObserveAsync(
        Ulid runId,
        string goal,
        string workingDir,
        DomainContext domain,
        ExecutionContract planContract,
        CancellationToken ct);
}
