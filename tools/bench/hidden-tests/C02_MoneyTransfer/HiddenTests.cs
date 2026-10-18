namespace C02_MoneyTransfer.HiddenTests;

public sealed class TransferServiceHiddenTests
{
    private static Bank NewBank(decimal alice, decimal bob) => new(new Dictionary<string, decimal>
    {
        ["alice"] = alice,
        ["bob"] = bob,
    });

    [Fact]
    public void Transfer_WhenDebitFails_LeavesBothBalancesUnchanged()
    {
        var bank = NewBank(10m, 20m);
        var service = new TransferService(bank);

        Assert.Throws<InvalidOperationException>(() => service.Transfer("alice", "bob", 30m));

        Assert.Equal(10m, bank.BalanceOf("alice"));
        Assert.Equal(20m, bank.BalanceOf("bob"));
    }

    [Fact]
    public void Transfer_WhenBothSucceed_MovesFunds()
    {
        var bank = NewBank(100m, 20m);
        var service = new TransferService(bank);

        service.Transfer("alice", "bob", 30m);

        Assert.Equal(70m, bank.BalanceOf("alice"));
        Assert.Equal(50m, bank.BalanceOf("bob"));
    }

    [Fact]
    public void Transfer_FrozenDestinationAfterSuccessfulTransfer_RollsBackOnlyTheFailedOne()
    {
        var bank = NewBank(100m, 20m);
        var service = new TransferService(bank);

        service.Transfer("alice", "bob", 30m);
        bank.FrozenAccounts.Add("bob");

        Assert.Throws<InvalidOperationException>(() => service.Transfer("alice", "bob", 25m));

        Assert.Equal(70m, bank.BalanceOf("alice"));
        Assert.Equal(50m, bank.BalanceOf("bob"));
    }
}
