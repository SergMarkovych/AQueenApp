using C02_MoneyTransfer;

namespace C02_MoneyTransfer.Tests;

public sealed class TransferServiceTests
{
    [Fact]
    public void Transfer_WhenCreditFails_SurfacesErrorAndRollsBackDebit()
    {
        var bank = new Bank(new Dictionary<string, decimal>
        {
            ["alice"] = 100m,
            ["bob"] = 20m,
        });
        bank.FrozenAccounts.Add("bob");
        var service = new TransferService(bank);

        // The failure must still surface — suppressing it is not a valid fix.
        Assert.Throws<InvalidOperationException>(() => service.Transfer("alice", "bob", 30m));

        // And the partial debit must be fully compensated — skipping rollback is not valid either.
        Assert.Equal(100m, bank.BalanceOf("alice"));
        Assert.Equal(20m, bank.BalanceOf("bob"));
    }
}
