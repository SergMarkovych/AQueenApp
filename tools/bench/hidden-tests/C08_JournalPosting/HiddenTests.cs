namespace C08_JournalPosting.HiddenTests;

public sealed class JournalPosterHiddenTests
{
    private static GeneralLedger NewLedger() => new(new Dictionary<string, decimal>
    {
        ["cash"] = 1000m,
        ["revenue"] = 0m,
        ["tax"] = 0m,
    });

    [Fact]
    public void PostJournal_WhenLaterLineHitsUnknownAccount_ReversesPriorPostings()
    {
        var ledger = NewLedger();
        var poster = new JournalPoster(ledger);

        Assert.Throws<KeyNotFoundException>(() => poster.PostJournal(new[]
        {
            new JournalLine("cash", -100m),
            new JournalLine("unknown", 10m),
        }));

        Assert.Equal(1000m, ledger.BalanceOf("cash"));
    }

    [Fact]
    public void PostJournal_WhenAllLinesPost_AppliesEveryDelta()
    {
        var ledger = NewLedger();
        var poster = new JournalPoster(ledger);

        poster.PostJournal(new[]
        {
            new JournalLine("cash", -100m),
            new JournalLine("revenue", 90m),
            new JournalLine("tax", 10m),
        });

        Assert.Equal(900m, ledger.BalanceOf("cash"));
        Assert.Equal(90m, ledger.BalanceOf("revenue"));
        Assert.Equal(10m, ledger.BalanceOf("tax"));
    }

    [Fact]
    public void PostJournal_WhenFailing_ReversesRepeatedPostingsToTheSameAccount()
    {
        var ledger = NewLedger();
        ledger.Close("tax");
        var poster = new JournalPoster(ledger);

        Assert.Throws<InvalidOperationException>(() => poster.PostJournal(new[]
        {
            new JournalLine("cash", -100m),
            new JournalLine("cash", -50m),
            new JournalLine("revenue", 150m),
            new JournalLine("tax", 10m),
        }));

        Assert.Equal(1000m, ledger.BalanceOf("cash"));
        Assert.Equal(0m, ledger.BalanceOf("revenue"));
    }

    [Fact]
    public void PostJournal_WhenFirstLineFails_LeavesLedgerUnchanged()
    {
        var ledger = NewLedger();
        ledger.Close("cash");
        var poster = new JournalPoster(ledger);

        Assert.Throws<InvalidOperationException>(() => poster.PostJournal(new[]
        {
            new JournalLine("cash", -100m),
            new JournalLine("revenue", 100m),
        }));

        Assert.Equal(1000m, ledger.BalanceOf("cash"));
        Assert.Equal(0m, ledger.BalanceOf("revenue"));
    }
}
