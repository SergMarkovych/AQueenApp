using C03_SeatAllocator;

namespace C03_SeatAllocator.Tests;

public sealed class SeatAllocatorTests
{
    [Fact]
    public void AllocateGroup_WhenOneRoomCannotFit_SurfacesErrorAndReleasesAll()
    {
        var book = new RoomBook(new[]
        {
            new Room("hall", 10),
            new Room("annex", 5),
            new Room("closet", 2),
        });
        var allocator = new SeatAllocator(book);

        var requests = new[]
        {
            new SeatAllocation("hall", 8),
            new SeatAllocation("annex", 4),
            new SeatAllocation("closet", 5), // exceeds capacity of 2 -> fails
        };

        // The failure must still surface.
        Assert.Throws<InvalidOperationException>(() => allocator.AllocateGroup(requests));

        // Every earlier reservation must be released — no room left partially booked.
        Assert.Equal(0, book["hall"].Reserved);
        Assert.Equal(0, book["annex"].Reserved);
        Assert.Equal(0, book["closet"].Reserved);
    }
}
