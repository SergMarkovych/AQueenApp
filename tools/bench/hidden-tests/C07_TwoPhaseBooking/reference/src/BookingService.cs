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

    public void Book(string customer, int seats, decimal amount)
    {
        _inventory.Hold(seats);
        try
        {
            _payment.Charge(customer, amount);
        }
        catch
        {
            _inventory.ReleaseHold(seats);
            throw;
        }

        _inventory.Confirm(seats);
    }
}
