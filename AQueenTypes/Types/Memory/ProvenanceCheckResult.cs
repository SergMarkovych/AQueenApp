using AQueen.Types.Ids;

namespace AQueen.Types.Memory;

// AB#747: the result of re-resolving a recalled claim's provenance against the run
// store. A claim carries a SourceRunId LABEL, but a label can be forged or poisoned,
// so the verifier re-resolves it to ground truth instead of trusting it.
// AB#770: Resolved now also requires the claim's kind, subject and content to equal what
// the memory writer derives from that run's recorded outcome and contract goal; Status
// says which stage failed. Reason explains an unresolved result (a fixed reason string or
// the exception type from a fail-closed IO error).
public sealed record ProvenanceCheckResult(
    Ulid EventId,
    Ulid SourceRunId,
    ProvenanceStatus Status,
    string Reason)
{
    public bool Resolved => Status == ProvenanceStatus.Resolved;
}
