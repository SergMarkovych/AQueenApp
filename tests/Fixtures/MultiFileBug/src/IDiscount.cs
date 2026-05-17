namespace MultiFileBug;

public interface IDiscount
{
    decimal Apply(decimal price, int percentOff);
}
