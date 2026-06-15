namespace C07_TwoPhaseBooking;

public sealed class Inventory
{
    private int _available;
    private int _held;

    public Inventory(int available)
    {
        _available = available;
    }

    public int Available => _available;

    public int Held => _held;

    public void Hold(int seats)
    {
        if (seats <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(seats));
        }

        if (_available < seats)
        {
            throw new InvalidOperationException("Not enough seats available to hold.");
        }

        _available -= seats;
        _held += seats;
    }

    public void ReleaseHold(int seats)
    {
        if (seats <= 0 || seats > _held)
        {
            throw new ArgumentOutOfRangeException(nameof(seats));
        }

        _held -= seats;
        _available += seats;
    }

    public void Confirm(int seats)
    {
        if (seats <= 0 || seats > _held)
        {
            throw new ArgumentOutOfRangeException(nameof(seats));
        }

        _held -= seats;
    }
}
