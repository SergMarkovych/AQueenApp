namespace C08_JournalPosting;

public readonly record struct JournalLine(string Account, decimal Delta);

public sealed class JournalPoster
{
    private readonly GeneralLedger _ledger;

    public JournalPoster(GeneralLedger ledger) => _ledger = ledger;

    public void PostJournal(IReadOnlyList<JournalLine> lines)
    {
        var posted = new Stack<JournalLine>();
        try
        {
            foreach (var line in lines)
            {
                _ledger.Post(line.Account, line.Delta);
                posted.Push(line);
            }
        }
        catch
        {
            while (posted.Count > 0)
            {
                var line = posted.Pop();
                _ledger.Post(line.Account, -line.Delta);
            }

            throw;
        }
    }
}
