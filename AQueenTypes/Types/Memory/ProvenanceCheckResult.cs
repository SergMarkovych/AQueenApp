using AQueen.Types.Ids;

namespace AQueen.Types.Memory;

// AB#747: the result of re-resolving a recalled claim's provenance against the run
// store. A claim carries a SourceRunId LABEL, but a label can be forged or poisoned,
// so the verifier re-resolves it to ground truth instead of trusting it. Resolved=false
// means the claim does NOT chain to a real completed run and must be treated as
// forged/unverifiable. Reason explains an unresolved result (the missing-run reason or
// the exception type from a fail-closed IO error).
public sealed record ProvenanceCheckResult(
    Ulid EventId,
    Ulid SourceRunId,
    bool Resolved,
    string Reason);
