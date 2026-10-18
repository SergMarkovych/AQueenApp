namespace C05_OrderPlacement;

public sealed class OrderService
{
    private readonly Inventory _inventory;
    private readonly PaymentGateway _payments;

    public OrderService(Inventory inventory, PaymentGateway payments)
    {
        _inventory = inventory;
        _payments = payments;
    }

    public bool Shipped { get; private set; }

    public void PlaceOrder(string sku, int qty, string card, decimal amount)
    {
        _inventory.Reserve(sku, qty);
        try
        {
            _payments.Charge(card, amount);
        }
        catch
        {
            _inventory.ReleaseReservation(sku, qty);
            throw;
        }

        Shipped = true;
    }
}
