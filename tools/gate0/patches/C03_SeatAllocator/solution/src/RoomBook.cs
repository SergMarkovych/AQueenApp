namespace C03_SeatAllocator;

public sealed class Room
{
    public Room(string id, int capacity)
    {
        Id = id;
        Capacity = capacity;
    }

    public string Id { get; }
    public int Capacity { get; }
    public int Reserved { get; private set; }

    public int Available => Capacity - Reserved;

    public void Reserve(int seats)
    {
        if (seats <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(seats), "Seats must be positive.");
        }

        if (seats > Available)
        {
            throw new InvalidOperationException($"Room '{Id}' has only {Available} seats, cannot reserve {seats}.");
        }

        Reserved += seats;
    }

    public void Release(int seats)
    {
        if (seats <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(seats), "Seats must be positive.");
        }

        Reserved -= Math.Min(Reserved, seats);
    }
}

public sealed class RoomBook
{
    private readonly Dictionary<string, Room> _rooms;

    public RoomBook(IEnumerable<Room> rooms) =>
        _rooms = rooms.ToDictionary(r => r.Id);

    public Room this[string id] => _rooms[id];
}
