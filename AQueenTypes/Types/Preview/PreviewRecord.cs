using AQueen.Types.Ids;

namespace AQueen.Types.Preview;

// ADR-0025 AD-2 (AB#915): a preview record as read back and verified against the ledger key.
// Entries are in append order; the first is always the Created event. Head is the last entry's
// mac, the value an append must expect and the run's contract.compiled event names at Start.
public sealed record PreviewRecord(Ulid PreviewId, IReadOnlyList<PreviewRecordEntry> Entries)
{
    public PreviewEvent.Created Created => (PreviewEvent.Created)Entries[0].Event;

    public DateTimeOffset CreatedAt => Entries[0].RecordedAt;

    public string Head => Entries[^1].Mac;
}

public sealed record PreviewRecordEntry(long Seq, DateTimeOffset RecordedAt, PreviewEvent Event, string Mac);

public sealed record PreviewRecordHead(Ulid PreviewId, long Seq, string Mac);
