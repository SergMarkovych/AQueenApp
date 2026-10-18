namespace RefactorRename;

public sealed class Cart
{
    private readonly List<decimal> _items = new();

    public void Add(decimal price)
    {
        _items.Add(price);
    }

    public decimal Total()
    {
        decimal sum = 0m;
        foreach (var item in _items)
        {
            sum += item;
        }
        return sum;
    }

    public decimal TotalWithTax(decimal taxRate)
    {
        return Total() * (1m + taxRate);
    }

    public string Receipt()
    {
        return $"Items: {_items.Count}, Total: {Total():F2}";
    }
}
