namespace RefactorRename;

public sealed class Cart
{
    private readonly List<decimal> _items = new();

    public void Add(decimal price)
    {
        _items.Add(price);
    }

    public decimal ComputeTotal()
    {
        decimal sum = 0m;
        foreach (var item in _items)
        {
            sum += item;
        }
        return sum;
    }

    public decimal ComputeTotalWithTax(decimal taxRate)
    {
        return ComputeTotal() * (1m + taxRate);
    }

    public string Receipt()
    {
        return $"Items: {_items.Count}, Total: {ComputeTotal():F2}";
    }
}
