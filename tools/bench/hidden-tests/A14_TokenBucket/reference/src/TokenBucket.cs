namespace A14_TokenBucket;

public sealed class TokenBucket
{
    private readonly double _capacity;
    private readonly double _refillPerSecond;

    public TokenBucket(double capacity, double refillPerSecond, double initialTokens)
    {
        _capacity = capacity;
        _refillPerSecond = refillPerSecond;
        Tokens = initialTokens;
    }

    public double Tokens { get; private set; }

    public void Refill(double elapsedSeconds)
    {
        var added = elapsedSeconds * _refillPerSecond;
        Tokens = Math.Min(_capacity, Tokens + added);
    }

    public void Deduct(double amount)
    {
        Tokens -= amount;
    }
}
