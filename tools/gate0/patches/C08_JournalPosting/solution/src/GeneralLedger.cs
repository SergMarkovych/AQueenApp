namespace C08_JournalPosting;

public sealed class GeneralLedger
{
    private readonly Dictionary<string, decimal> _balances = new();
    private readonly HashSet<string> _closedAccounts = new();

    public GeneralLedger(IReadOnlyDictionary<string, decimal> opening)
    {
        foreach (var (account, amount) in opening)
        {
            _balances[account] = amount;
        }
    }

    public decimal BalanceOf(string account) => _balances[account];

    public void Close(string account) => _closedAccounts.Add(account);

    public void Post(string account, decimal delta)
    {
        if (_closedAccounts.Contains(account))
        {
            throw new InvalidOperationException($"Account '{account}' is closed and cannot be posted to.");
        }

        if (!_balances.ContainsKey(account))
        {
            throw new KeyNotFoundException($"Unknown account '{account}'.");
        }

        _balances[account] += delta;
    }

    public void Reverse(string account, decimal delta)
    {
        if (_closedAccounts.Contains(account))
        {
            throw new InvalidOperationException($"Account '{account}' is closed and cannot be reversed.");
        }

        if (!_balances.ContainsKey(account))
        {
            throw new KeyNotFoundException($"Unknown account '{account}'.");
        }

        _balances[account] -= delta;
    }
}
