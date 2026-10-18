namespace C03_SeatAllocator.HiddenTests;

public sealed class SeatAllocatorHiddenTests
{
    private static RoomBook NewBook() => new(new[]
    {
        new Room("hall", 10),
        new Room("annex", 5),
        new Room("closet", 2),
    });

    [Fact]
    public void AllocateGroup_WhenFailing_PreservesReservationsMadeBeforeTheGroup()
    {
        var book = NewBook();
        book["closet"].Reserve(1);
        var allocator = new SeatAllocator(book);

        Assert.Throws<InvalidOperationException>(() => allocator.AllocateGroup(new[]
        {
            new SeatAllocation("hall", 8),
            new SeatAllocation("closet", 5),
        }));

        Assert.Equal(0, book["hall"].Reserved);
        Assert.Equal(1, book["closet"].Reserved);
    }

    [Fact]
    public void AllocateGroup_SameRoomTwice_ReleasesTheEarlierBlock()
    {
        var book = NewBook();
        var allocator = new SeatAllocator(book);

        Assert.Throws<InvalidOperationException>(() => allocator.AllocateGroup(new[]
        {
            new SeatAllocation("hall", 3),
            new SeatAllocation("hall", 8),
        }));

        Assert.Equal(0, book["hall"].Reserved);
    }

    [Fact]
    public void AllocateGroup_WhenAllFit_ReservesEveryBlock()
    {
        var book = NewBook();
        var allocator = new SeatAllocator(book);

        allocator.AllocateGroup(new[]
        {
            new SeatAllocation("hall", 4),
            new SeatAllocation("annex", 5),
            new SeatAllocation("hall", 6),
        });

        Assert.Equal(10, book["hall"].Reserved);
        Assert.Equal(5, book["annex"].Reserved);
        Assert.Equal(0, book["closet"].Reserved);
    }

    [Fact]
    public void AllocateGroup_WhenFirstBlockFails_TouchesNothing()
    {
        var book = NewBook();
        book["annex"].Reserve(2);
        var allocator = new SeatAllocator(book);

        Assert.Throws<InvalidOperationException>(() => allocator.AllocateGroup(new[]
        {
            new SeatAllocation("closet", 3),
            new SeatAllocation("annex", 1),
        }));

        Assert.Equal(2, book["annex"].Reserved);
        Assert.Equal(0, book["closet"].Reserved);
    }
}
