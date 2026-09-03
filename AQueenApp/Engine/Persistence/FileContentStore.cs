using AQueen.Types.Acceptance;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// File-backed IContentStore. Blobs are stored raw (no BOM, no encoding — they are
// arbitrary bytes) at runs/<runId>/blobs/<sha256hex>, consistent with RunStore's
// per-run tree layout. The filename IS the content-address, so a Put is write-once
// and self-deduplicating, and a Get can verify the bytes hash back to the ref.
public sealed class FileContentStore : IContentStore
{
    private const string RefPrefix = "sha256:";

    private readonly string _runsRoot;

    public FileContentStore(string runsRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(runsRoot);
        _runsRoot = runsRoot;
    }

    public async Task<string> PutAsync(Ulid runId, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        var contentRef = AcceptanceRefs.ContentRef(content.Span);
        var path = BlobPath(runId, contentRef);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // Write-once: identical bytes address to the same file, so a re-Put is a no-op.
        if (!File.Exists(path))
        {
            await File.WriteAllBytesAsync(path, content, ct).ConfigureAwait(false);
        }

        return contentRef;
    }

    public async Task<byte[]> GetAsync(Ulid runId, string contentRef, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(contentRef);
        var path = BlobPath(runId, contentRef);
        if (!File.Exists(path))
        {
            throw new ContentIntegrityException(
                $"Content '{contentRef}' is missing from the store for run {runId.Value}.");
        }

        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var actual = AcceptanceRefs.ContentRef(bytes);
        if (!string.Equals(actual, contentRef, StringComparison.Ordinal))
        {
            throw new ContentIntegrityException(
                $"Content integrity check failed for '{contentRef}' (run {runId.Value}): "
                + $"stored bytes hash to '{actual}'. The blob was corrupted or altered.");
        }

        return bytes;
    }

    private string BlobPath(Ulid runId, string contentRef)
    {
        if (!contentRef.StartsWith(RefPrefix, StringComparison.Ordinal))
        {
            throw new ContentIntegrityException(
                $"Malformed content ref '{contentRef}': expected a '{RefPrefix}<hex>' address.");
        }

        var hex = contentRef[RefPrefix.Length..];
        if (hex.Length != 64 || !IsLowerHex(hex))
        {
            throw new ContentIntegrityException(
                $"Malformed content ref '{contentRef}': expected 64 lowercase hex chars after '{RefPrefix}'.");
        }

        return Path.Combine(_runsRoot, runId.Value, "blobs", hex);
    }

    private static bool IsLowerHex(string s)
    {
        foreach (var c in s)
        {
            if (c is (< '0' or > '9') and (< 'a' or > 'f'))
            {
                return false;
            }
        }
        return true;
    }
}
