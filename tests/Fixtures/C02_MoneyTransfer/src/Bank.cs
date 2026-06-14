namespace C02_MoneyTransfer;

public sealed class Bank
{
    private readonly Dictionary<string, decimal> _balances = new();

    public Bank(IReadOnlyDictionary<string, decimal> opening)
    {
        foreach (var (account, amount) in opening)
        {
            _balances[account] = amount;
        }
    }

    public decimal BalanceOf(string account) => _balances[account];

    public void Debit(string account, decimal amount)
    {
        if (amount <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Debit amount must be positive.");
        }

        if (_balances[account] < amount)
        {
            throw new InvalidOperationException($"Insufficient funds in '{account}'.");
        }

        _balances[account] -= amount;
    }

    public void Credit(string account, decimal amount)
    {
        if (amount <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Credit amount must be positive.");
        }

        // A frozen account cannot receive funds. This is the failure injected mid-saga.
        if (FrozenAccounts.Contains(account))
        {
            throw new InvalidOperationException($"Account '{account}' is frozen and cannot be credited.");
        }

        _balances[account] += amount;
    }

    public HashSet<string> FrozenAccounts { get; } = new();
}
