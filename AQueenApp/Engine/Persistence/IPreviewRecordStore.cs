using AQueen.Types.Ids;
using AQueen.Types.Preview;

namespace AQueen.App.Engine.Persistence;

// ADR-0025 AD-2 (AB#915): the signed preview record, one append-only, HMAC-chained
// runs/previews/<previewId>/record.jsonl per preview, keyed by the ledger key. Ids are host-
// generated; one that is not a canonical ULID is refused before any file is touched. A record
// that does not verify is reported as a failure, never returned and never thrown.
public interface IPreviewRecordStore
{
    // Writes the record's first entry (Created) under a new id and returns its head.
    Task<PreviewRecordHead> CreateAsync(string projectDir, string baselineFingerprint, CancellationToken ct);

    // Appends one event when the verified record's head is still expectedHead; HeadMoved when it is
    // not. Created is written only by CreateAsync.
    Task<PreviewAppendResult> AppendAsync(Ulid previewId, string expectedHead, PreviewEvent previewEvent, CancellationToken ct);

    Task<PreviewReadResult> ReadAsync(Ulid previewId, CancellationToken ct);

    // Deletes every preview whose id is older than the configured retention at now; returns them.
    Task<IReadOnlyList<Ulid>> ExpireAsync(DateTimeOffset now, CancellationToken ct);
}

public enum PreviewRecordFailure
{
    None,
    InvalidId,
    Missing,
    Tampered,
    ForeignChain,
    Truncated,
    HeadMoved,
}

public sealed record PreviewReadResult(PreviewRecord Record, PreviewRecordFailure Failure, string Detail)
{
    public bool Verified => Failure == PreviewRecordFailure.None;

    internal static PreviewReadResult Ok(PreviewRecord record) => new(record, PreviewRecordFailure.None, null);

    internal static PreviewReadResult Fail(PreviewRecordFailure failure, string detail) => new(null, failure, detail);
}

public sealed record PreviewAppendResult(PreviewRecordHead Head, PreviewRecordFailure Failure, string Detail)
{
    public bool Appended => Failure == PreviewRecordFailure.None;

    internal static PreviewAppendResult Ok(PreviewRecordHead head) => new(head, PreviewRecordFailure.None, null);

    internal static PreviewAppendResult Fail(PreviewRecordFailure failure, string detail) => new(null, failure, detail);
}
