namespace MultiFileBug;

public sealed class PercentDiscount : IDiscount
{
    public decimal Apply(decimal price, int percentOff)
    {
        return price - (price * percentOff / 100m);
    }
}
