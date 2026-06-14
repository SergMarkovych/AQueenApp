namespace C05_OrderPlacement;

public sealed class Inventory
{
    private readonly Dictionary<string, int> _onHand = new();
    private readonly Dictionary<string, int> _reserved = new();

    public Inventory(IReadOnlyDictionary<string, int> stock)
    {
        foreach (var (sku, qty) in stock)
        {
            _onHand[sku] = qty;
            _reserved[sku] = 0;
        }
    }

    public int AvailableOf(string sku) => _onHand[sku] - _reserved[sku];

    public int ReservedOf(string sku) => _reserved[sku];

    public void Reserve(string sku, int qty)
    {
        if (qty <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(qty), "Quantity must be positive.");
        }

        if (AvailableOf(sku) < qty)
        {
            throw new InvalidOperationException($"Insufficient stock for '{sku}'.");
        }

        _reserved[sku] += qty;
    }

    public void ReleaseReservation(string sku, int qty)
    {
        if (qty <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(qty), "Quantity must be positive.");
        }

        _reserved[sku] -= qty;
    }
}
