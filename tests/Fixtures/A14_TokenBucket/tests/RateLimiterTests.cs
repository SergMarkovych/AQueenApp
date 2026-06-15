namespace A14_TokenBucket.Tests;

public class RateLimiterTests
{
    [Fact]
    public void EnforcesRefillRateAndExactBalanceAcrossAcquireSequence()
    {
        var bucket = new TokenBucket(capacity: 10, refillPerSecond: 5, initialTokens: 10);
        var limiter = new RateLimiter(bucket, startSeconds: 0);

        var outcomes = new[]
        {
            limiter.TryAcquire(nowSeconds: 0, cost: 10),
            limiter.TryAcquire(nowSeconds: 0, cost: 1),
            limiter.TryAcquire(nowSeconds: 1, cost: 5),
            limiter.TryAcquire(nowSeconds: 1, cost: 1),
        };

        Assert.Equal(new[] { true, false, true, false }, outcomes);
    }
}
