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

    public void AllocateGroup(IReadOnlyList<SeatAllocation> requests)
    {
        var reserved = new Stack<SeatAllocation>();
        try
        {
            foreach (var request in requests)
            {
                _book[request.RoomId].Reserve(request.Seats);
                reserved.Push(request);
            }
        }
        catch
        {
            while (reserved.Count > 0)
            {
                var done = reserved.Pop();
                _book[done.RoomId].Release(done.Seats);
            }

            throw;
        }
    }
}
