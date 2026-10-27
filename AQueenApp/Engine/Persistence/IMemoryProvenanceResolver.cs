using AQueen.Types.Memory;

namespace AQueen.App.Engine.Persistence;

// AB#747: re-resolves each recalled claim's SourceRunId against the run store's ground
// truth (a written outcome for that run). Deterministic; no LLM. Closes the provenance
// SPOF from AB#746: a claim's SourceRunId label could be forged/poisoned, so it is
// re-resolved rather than trusted. Per-claim fail-closed — a check that cannot confirm a
// real completed run yields an unresolved result, never a throw (OperationCanceledException
// excepted).
//
// AB#770 closed the AB#747 residual (a real run id copied onto forged content): Resolved
// now also requires the claim to equal the memory event that run's recorded outcome and
// contract goal produce. AB#832: outcome.json is signed and must verify. Still open:
// contract.json is not tamper-evident, so an actor who can write the run tree as well as
// memory can still rewrite the goal a claim's subject is checked against.
public interface IMemoryProvenanceResolver
{
    Task<IReadOnlyList<ProvenanceCheckResult>> ResolveAsync(RecallContext recall, CancellationToken ct);
}
