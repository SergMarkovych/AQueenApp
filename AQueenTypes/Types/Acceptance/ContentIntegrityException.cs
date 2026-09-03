namespace AQueen.Types.Acceptance;

// AB#753: raised by the content-addressed store when a blob read fails its integrity
// check — the bytes on disk do not hash to the sha256 ref they were requested by, or
// the blob is missing. Fail-closed: a content_ref that cannot be resolved to its exact
// original bytes is an error, never a silently-returned wrong payload.
public sealed class ContentIntegrityException : Exception
{
    public ContentIntegrityException(string message)
        : base(message)
    {
    }

    public ContentIntegrityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ContentIntegrityException()
    {
    }
}
