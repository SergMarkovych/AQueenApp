namespace AQueen.Types.Memory;

// AB#770: Resolved is declared last so default(ProvenanceStatus) is never a resolved claim.
public enum ProvenanceStatus
{
    SourceMissing,
    SourceUnreadable,
    ContentMismatch,
    Resolved,
}
