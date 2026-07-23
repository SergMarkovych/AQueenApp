using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#747: the narrow ground-truth seam the provenance resolver depends on — "does a
// completed run tree (a written outcome) exist for this run id?". Extracted from RunStore
// so the resolver's per-claim fail-closed guarantee is a TESTABLE property: a probe that
// throws exercises the catch that a File.Exists on a well-formed typed path never would.
// RunStoreOutcomeProbe is the production delegate.
public interface IRunOutcomeProbe
{
    bool HasOutcome(Ulid runId);
}
