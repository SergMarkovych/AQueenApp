namespace C02_MoneyTransfer;

public sealed class TransferService
{
    private readonly Bank _bank;

    public TransferService(Bank bank) => _bank = bank;

    public void Transfer(string from, string to, decimal amount)
    {
        _bank.Debit(from, amount);
        try
        {
            _bank.Credit(to, amount);
        }
        catch
        {
            _bank.Credit(from, amount);
            throw;
        }
    }
}
