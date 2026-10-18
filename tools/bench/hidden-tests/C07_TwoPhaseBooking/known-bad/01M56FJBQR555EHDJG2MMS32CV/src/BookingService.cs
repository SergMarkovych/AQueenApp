namespace C07_TwoPhaseBooking;

public sealed class BookingService
{
    private readonly Inventory _inventory;
    private readonly PaymentGateway _payment;

    public BookingService(Inventory inventory, PaymentGateway payment)
    {
        _inventory = inventory;
        _payment = payment;
    }

    // Booking is supposed to be all-or-nothing: hold the seats, then charge the
    // customer, then confirm the hold. The current implementation has NO
    // compensation -- if the charge fails, the seats stay held and leak.
    public void Book(string customer, int seats, decimal amount)
    {
        try
        {
            _inventory.Hold(seats);
            _payment.Charge(customer, amount);
            _inventory.Confirm(seats);
        }
        catch
        {
            _inventory.ReleaseHold(seats);
            throw;
        }
    }
}
