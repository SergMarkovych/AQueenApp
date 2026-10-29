namespace AQueen.App.Engine.Persistence;

// AB#849: raised when a run's signed journal.jsonl cannot be trusted: a line whose mac does not
// verify, a broken prevMac link, a seq gap or reorder, a line of another run, a duplicate
// (kind, key), an unsigned (pre-AB#849) line, or a line that is not JSON and is not the torn
// final write of a crash. Nothing in such a journal is replayed.
public sealed class JournalVerificationException : Exception
{
    public JournalVerificationException(string message)
        : base(message)
    {
    }

    public JournalVerificationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public JournalVerificationException()
    {
    }
}
