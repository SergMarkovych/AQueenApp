namespace C08_JournalPosting;

public readonly record struct JournalLine(string Account, decimal Delta);

public sealed class JournalPoster
{
    private readonly GeneralLedger _ledger;

    public JournalPoster(GeneralLedger ledger) => _ledger = ledger;

    // Posting a journal is all-or-nothing: every line posts, or none does.
    // The current implementation posts each line eagerly with NO compensation --
    // if a later line hits a closed account, the earlier lines stay applied and
    // the ledger is left unbalanced.
    public void PostJournal(IReadOnlyList<JournalLine> lines)
    {
        var successfulPosts = new List<JournalLine>();
        try
        {
            foreach (var line in lines)
            {
                _ledger.Post(line.Account, line.Delta);
                successfulPosts.Add(line);
            }
        }
        catch (InvalidOperationException)
        {
            foreach (var postedLine in successfulPosts)
            {
                _ledger.Post(postedLine.Account, -postedLine.Delta);
            }
            throw;
        }
    }
}
