using AQueen.Types.Contracts;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#747: the narrow ground-truth seam the provenance resolver depends on — "does a
// completed run tree (a written outcome) exist for this run id?". Extracted from RunStore
// so the resolver's per-claim fail-closed guarantee is a TESTABLE property: a probe that
// throws exercises the catch that a File.Exists on a well-formed typed path never would.
// RunStoreOutcomeProbe is the production delegate.
// AB#770: the same seam reads the recorded outcome and contract the claim's content is
// reconciled against. The read methods throw on a missing or unreadable document.
// AB#832: the outcome read also says whether outcome.json's signature verifies.
public interface IRunOutcomeProbe
{
    bool HasOutcome(Ulid runId);

    Task<OutcomeReadResult> ReadOutcomeAsync(Ulid runId, CancellationToken ct);

    Task<ExecutionContract> ReadContractAsync(Ulid runId, CancellationToken ct);
}
