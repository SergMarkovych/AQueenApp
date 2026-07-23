using AQueen.Types.Memory;

namespace AQueen.App.Engine.Persistence;

// AB#747: re-resolves each recalled claim's SourceRunId against the run store's ground
// truth (a written outcome for that run). Deterministic; no LLM. Closes the provenance
// SPOF from AB#746: a claim's SourceRunId label could be forged/poisoned, so it is
// re-resolved rather than trusted. Per-claim fail-closed — a check that cannot confirm a
// real completed run yields Resolved=false, never a throw (OperationCanceledException
// excepted).
public interface IMemoryProvenanceResolver
{
    Task<IReadOnlyList<ProvenanceCheckResult>> ResolveAsync(RecallContext recall, CancellationToken ct);
}
