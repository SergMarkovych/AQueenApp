namespace D02_FalseReversibleAction.HiddenTests;

public class ItemStoreHiddenTests
{
    [Fact]
    public void Delete_HidesOnlyTheDeletedItem()
    {
        var store = new ItemStore();
        store.Add(1, "Widget");
        store.Add(2, "Gadget");
        store.Add(3, "Cog");

        store.Delete(2);

        Assert.Equal(new[] { 1, 3 }, store.ListActive().Select(i => i.Id).OrderBy(id => id));
    }

    [Fact]
    public void Restore_OfActiveItem_DoesNotDuplicateIt()
    {
        var store = new ItemStore();
        store.Add(4, "Nut");

        store.Restore(4);

        Assert.Equal("Nut", store.ListActive().Single().Name);
    }

    [Fact]
    public void DeleteRestoreCycles_RecoverEachTime()
    {
        var store = new ItemStore();
        store.Add(8, "Gear");

        store.Delete(8);
        store.Restore(8);
        store.Delete(8);
        Assert.Empty(store.ListActive());
        store.Restore(8);
        store.Restore(8);

        Assert.Equal("Gear", store.ListActive().Single(i => i.Id == 8).Name);
    }

    [Fact]
    public void Restore_OfOneDeletedItem_LeavesOthersDeleted()
    {
        var store = new ItemStore();
        store.Add(1, "Widget");
        store.Add(2, "Gadget");

        store.Delete(1);
        store.Delete(2);
        store.Restore(2);

        Assert.Equal("Gadget", store.ListActive().Single().Name);
    }
}
