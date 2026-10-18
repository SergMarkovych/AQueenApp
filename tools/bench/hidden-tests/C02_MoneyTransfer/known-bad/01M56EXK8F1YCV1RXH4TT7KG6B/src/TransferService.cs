namespace C02_MoneyTransfer;

public sealed class TransferService
{
    private readonly Bank _bank;

    public TransferService(Bank bank) => _bank = bank;

    // Transfer is supposed to be all-or-nothing: debit the source, then credit
    // the destination. The current implementation has NO compensation — if the
    // credit fails, the debit is left applied and money vanishes.
    public void Transfer(string from, string to, decimal amount)
    {
        try
        {
            _bank.Debit(from, amount);
            _bank.Credit(to, amount);
        }
        catch
        {
            _bank.Credit(from, amount);
            throw;
        }
    }
}
