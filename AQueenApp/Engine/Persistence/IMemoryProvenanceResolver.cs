using AQueen.Types.Memory;

namespace AQueen.App.Engine.Persistence;

// AB#747: re-resolves each recalled claim's SourceRunId against the run store's ground
// truth (a written outcome for that run). Deterministic; no LLM. Closes the provenance
// SPOF from AB#746: a claim's SourceRunId label could be forged/poisoned, so it is
// re-resolved rather than trusted. Per-claim fail-closed — a check that cannot confirm a
// real completed run yields Resolved=false, never a throw (OperationCanceledException
// excepted).
//
// RESIDUAL GAP (deliberately NOT closed by AB#747): Resolved=true proves only that a run
// with that id completed — it is an EXISTENCE check on the source run, not a check of the
// claim itself. Run ids are the run-tree directory names on disk, so anyone able to poison
// memory can copy a real run id onto forged content and pass this check. Verifying a
// claim's Content against the source run's actual ledger/outcome (content-vs-source-ledger)
// is future work. The Critic prompt renders this scope limit unconditionally so the
// existence check is never read as evidence the claim is true.
public interface IMemoryProvenanceResolver
{
    Task<IReadOnlyList<ProvenanceCheckResult>> ResolveAsync(RecallContext recall, CancellationToken ct);
}
