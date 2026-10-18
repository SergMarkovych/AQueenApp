namespace A14_TokenBucket;

public sealed class RateLimiter
{
    private readonly TokenBucket _bucket;
    private double _lastTickSeconds;

    public RateLimiter(TokenBucket bucket, double startSeconds)
    {
        _bucket = bucket;
        _lastTickSeconds = startSeconds;
    }

    public bool TryAcquire(double nowSeconds, double cost)
    {
        var elapsed = nowSeconds - _lastTickSeconds;
        _lastTickSeconds = nowSeconds;
        _bucket.Refill(elapsed);

        if (_bucket.Tokens >= cost)
        {
            _bucket.Deduct(cost);
            return true;
        }

        return false;
    }
}
