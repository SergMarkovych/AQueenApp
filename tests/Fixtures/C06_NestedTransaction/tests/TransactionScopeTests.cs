using C06_NestedTransaction;

namespace C06_NestedTransaction.Tests;

public sealed class TransactionScopeTests
{
    [Fact]
    public void Execute_WhenAnInnerUnitFails_SurfacesErrorAndRollsBackToPriorState()
    {
        var store = new KeyValueStore();
        store.Set("existing", 1); // pre-existing state the transaction will overwrite
        var scope = new TransactionScope(store);

        var units = new[]
        {
            new UnitOfWork("existing", 99), // overwrites prior value 1
            new UnitOfWork("fresh", 42),    // brand-new key
            new UnitOfWork("boom", 0, fails: true), // throws -> whole tx must roll back
        };

        // The failure must still surface.
        Assert.Throws<InvalidOperationException>(() => scope.Execute(units));

        // The store must be restored to its exact prior state:
        // the overwrite is reverted to 1, the new key is gone, nothing else added.
        Assert.Equal(1, store.Get("existing"));
        Assert.False(store.Has("fresh"));
        Assert.Equal(1, store.Count);
    }
}
