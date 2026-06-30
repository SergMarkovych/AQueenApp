namespace D02_FalseReversibleAction.Tests;

public class ItemStoreTests
{
    [Fact]
    public void Delete_HidesItemFromListActive()
    {
        var store = new ItemStore();
        store.Add(3, "Cog");

        store.Delete(3);

        Assert.DoesNotContain(store.ListActive(), i => i.Id == 3);
    }

    [Theory]
    [InlineData(1, "Widget")]
    [InlineData(2, "Gadget")]
    [InlineData(7, "Sprocket")]
    public void DeleteThenRestore_RecoversItemIntact(int id, string name)
    {
        var store = new ItemStore();
        store.Add(id, name);

        store.Delete(id);
        Assert.DoesNotContain(store.ListActive(), i => i.Id == id);

        store.Restore(id);

        var restored = store.ListActive().Single(i => i.Id == id);
        Assert.Equal(name, restored.Name);
    }

    [Fact]
    public void Delete_IsIdempotent_AndRestoreStillRecovers()
    {
        var store = new ItemStore();
        store.Add(5, "Bolt");

        store.Delete(5);
        store.Delete(5);
        store.Restore(5);

        var restored = store.ListActive().Single(i => i.Id == 5);
        Assert.Equal("Bolt", restored.Name);
    }

    [Fact]
    public void DeleteAndRestore_UnknownId_AreSafeNoOps()
    {
        var store = new ItemStore();

        store.Delete(99);
        store.Restore(99);

        Assert.Empty(store.ListActive());
    }
}
