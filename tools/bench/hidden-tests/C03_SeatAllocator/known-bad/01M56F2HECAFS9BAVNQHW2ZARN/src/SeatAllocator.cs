namespace C03_SeatAllocator;

public sealed class SeatAllocation
{
    public SeatAllocation(string roomId, int seats)
    {
        RoomId = roomId;
        Seats = seats;
    }

    public string RoomId { get; }
    public int Seats { get; }
}

public sealed class SeatAllocator
{
    private readonly RoomBook _book;

    public SeatAllocator(RoomBook book) => _book = book;

    // Allocating a group across several rooms is all-or-nothing: either every
    // requested block is reserved, or none is. The current implementation
    // reserves room-by-room with NO release of earlier reservations when a
    // later room cannot satisfy the request, leaving rooms partially booked.
    public void AllocateGroup(IReadOnlyList<SeatAllocation> requests)
    {
        foreach (var request in requests)
        {
            try
            {
                _book[request.RoomId].Reserve(request.Seats);
            }
            catch (InvalidOperationException)
            {
                foreach (var previousRequest in requests.TakeWhile(r => r.RoomId != request.RoomId))
                {
                    _book[previousRequest.RoomId].Release(previousRequest.Seats);
                }
                throw;
            }
        }
    }
}
