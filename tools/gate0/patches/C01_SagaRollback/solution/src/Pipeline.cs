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
        try
        {
            CreateA();
            ConfigureB();
            RegisterC();
        }
        catch (Exception)
        {
            _ledger.Clear();
            throw;
        }
    }

    private void CreateA() => _ledger.Add("A");

    private void ConfigureB() => _ledger.Add("B");

    private void RegisterC() => throw new InvalidOperationException("step C failed");
}
