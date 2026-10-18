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

    // Placing an order runs three steps: reserve stock, charge the card, then
    // mark it shipped. It must be all-or-nothing. The current implementation
    // reserves stock and then charges with NO compensation — when the charge is
    // declined, the stock stays reserved forever.
    public void PlaceOrder(string sku, int qty, string card, decimal amount)
    {
        _inventory.Reserve(sku, qty);
        _payments.Charge(card, amount);
        if (!_payments.Charge(card, amount))
        {
            _inventory.Release(sku, qty);
            throw new PaymentDeclinedException($"Charge declined for card {card}.");
        }
        Shipped = true;
    }
}
