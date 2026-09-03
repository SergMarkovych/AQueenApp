using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#753: content-addressed blob store for the heavy payloads an Evidence Bundle
// references by sha256 (contentRef) instead of inlining. Put returns the ref; Get is
// integrity-verified — it recomputes the hash of the bytes on disk and fails closed
// (ContentIntegrityException) on any mismatch, so a resolved ref always yields the
// exact original bytes. Blobs live under the run tree (runs/<runId>/blobs/<sha256>).
public interface IContentStore
{
    // Stores content under its sha256 content-address and returns the "sha256:<hex>"
    // ref. Idempotent: identical bytes map to the same address (write-once).
    Task<string> PutAsync(Ulid runId, ReadOnlyMemory<byte> content, CancellationToken ct);

    // Resolves a "sha256:<hex>" ref to its exact bytes. Throws ContentIntegrityException
    // when the blob is missing or its bytes do not hash back to the requested ref.
    Task<byte[]> GetAsync(Ulid runId, string contentRef, CancellationToken ct);
}
