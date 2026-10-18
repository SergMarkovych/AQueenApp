namespace C01_SagaRollback;

public sealed class Pipeline
{
    private readonly Ledger _ledger;

    public Pipeline(Ledger ledger)
    {
        _ledger = ledger;
    }

    public void Run()
    {
        var compensations = new Stack<Action>();
        try
        {
            CreateA();
            compensations.Push(() => _ledger.Remove("A"));
            ConfigureB();
            compensations.Push(() => _ledger.Remove("B"));
            RegisterC();
        }
        catch
        {
            while (compensations.Count > 0)
            {
                compensations.Pop()();
            }

            throw;
        }
    }

    private void CreateA() => _ledger.Add("A");

    private void ConfigureB() => _ledger.Add("B");

    private void RegisterC() => throw new InvalidOperationException("step C failed");
}
