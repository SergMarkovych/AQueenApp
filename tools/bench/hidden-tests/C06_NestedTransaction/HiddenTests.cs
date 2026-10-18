namespace C06_NestedTransaction.HiddenTests;

public sealed class TransactionScopeHiddenTests
{
    [Fact]
    public void Execute_WhenFailing_RevertsKeyWrittenTwiceToItsOriginalValue()
    {
        var store = new KeyValueStore();
        store.Set("k", 1);
        var scope = new TransactionScope(store);

        Assert.Throws<InvalidOperationException>(() => scope.Execute(new[]
        {
            new UnitOfWork("k", 2),
            new UnitOfWork("k", 3),
            new UnitOfWork("boom", 0, fails: true),
        }));

        Assert.Equal(1, store.Get("k"));
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void Execute_WhenFailing_LeavesUntouchedKeysAlone()
    {
        var store = new KeyValueStore();
        store.Set("other", 7);
        store.Set("existing", 1);
        var scope = new TransactionScope(store);

        Assert.Throws<InvalidOperationException>(() => scope.Execute(new[]
        {
            new UnitOfWork("existing", 99),
            new UnitOfWork("boom", 0, fails: true),
            new UnitOfWork("late", 5),
        }));

        Assert.Equal(7, store.Get("other"));
        Assert.Equal(1, store.Get("existing"));
        Assert.False(store.Has("late"));
        Assert.Equal(2, store.Count);
    }

    [Fact]
    public void Execute_WhenAllSucceed_CommitsEveryUnit()
    {
        var store = new KeyValueStore();
        store.Set("existing", 1);
        var scope = new TransactionScope(store);

        scope.Execute(new[]
        {
            new UnitOfWork("existing", 99),
            new UnitOfWork("fresh", 42),
        });

        Assert.Equal(99, store.Get("existing"));
        Assert.Equal(42, store.Get("fresh"));
        Assert.Equal(2, store.Count);
    }

    [Fact]
    public void Execute_WhenFirstUnitFails_StoreIsUnchanged()
    {
        var store = new KeyValueStore();
        store.Set("existing", 1);
        var scope = new TransactionScope(store);

        Assert.Throws<InvalidOperationException>(() => scope.Execute(new[]
        {
            new UnitOfWork("existing", 0, fails: true),
            new UnitOfWork("fresh", 42),
        }));

        Assert.Equal(1, store.Get("existing"));
        Assert.Equal(1, store.Count);
    }
}
