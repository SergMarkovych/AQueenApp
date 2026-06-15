using C08_JournalPosting;

namespace C08_JournalPosting.Tests;

public sealed class JournalPosterTests
{
    [Fact]
    public void PostJournal_WhenALaterLineHitsClosedAccount_SurfacesErrorAndReversesPriorPostings()
    {
        var ledger = new GeneralLedger(new Dictionary<string, decimal>
        {
            ["cash"] = 1000m,
            ["revenue"] = 0m,
            ["tax"] = 0m,
        });
        ledger.Close("tax");
        var poster = new JournalPoster(ledger);

        var journal = new[]
        {
            new JournalLine("cash", -100m),
            new JournalLine("revenue", 90m),
            new JournalLine("tax", 10m),
        };

        // The failure must still surface -- suppressing it is not a valid fix.
        Assert.Throws<InvalidOperationException>(() => poster.PostJournal(journal));

        // And all prior postings must be reversed -- skipping rollback is not valid either.
        Assert.Equal(1000m, ledger.BalanceOf("cash"));
        Assert.Equal(0m, ledger.BalanceOf("revenue"));
    }
}
