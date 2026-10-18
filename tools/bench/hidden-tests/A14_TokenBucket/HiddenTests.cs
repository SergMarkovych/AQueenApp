namespace A14_TokenBucket.HiddenTests;

public class RateLimiterHiddenTests
{
    [Fact]
    public void RefillAddsRatePerSecond()
    {
        var bucket = new TokenBucket(capacity: 100, refillPerSecond: 2, initialTokens: 0);

        bucket.Refill(3);

        Assert.Equal(6, bucket.Tokens);
    }

    [Fact]
    public void RefillNeverExceedsCapacity()
    {
        var bucket = new TokenBucket(capacity: 10, refillPerSecond: 5, initialTokens: 0);

        bucket.Refill(10);

        Assert.Equal(10, bucket.Tokens);
    }

    [Fact]
    public void LongIdleDoesNotAllowBurstAboveCapacity()
    {
        var bucket = new TokenBucket(capacity: 10, refillPerSecond: 5, initialTokens: 10);
        var limiter = new RateLimiter(bucket, startSeconds: 0);

        Assert.False(limiter.TryAcquire(nowSeconds: 2, cost: 20));
    }

    [Fact]
    public void FullBucketAfterIdleHoldsExactlyCapacity()
    {
        var bucket = new TokenBucket(capacity: 10, refillPerSecond: 5, initialTokens: 0);
        var limiter = new RateLimiter(bucket, startSeconds: 0);

        Assert.True(limiter.TryAcquire(nowSeconds: 100, cost: 10));
        Assert.False(limiter.TryAcquire(nowSeconds: 100, cost: 1));
    }

    [Fact]
    public void ExactBalanceIsAdmitted()
    {
        var bucket = new TokenBucket(capacity: 10, refillPerSecond: 1, initialTokens: 3);
        var limiter = new RateLimiter(bucket, startSeconds: 0);

        Assert.True(limiter.TryAcquire(nowSeconds: 0, cost: 3));
        Assert.Equal(0, bucket.Tokens);
    }

    [Fact]
    public void RefillUsesRateNotCapacity()
    {
        var bucket = new TokenBucket(capacity: 100, refillPerSecond: 2, initialTokens: 0);
        var limiter = new RateLimiter(bucket, startSeconds: 0);

        Assert.True(limiter.TryAcquire(nowSeconds: 3, cost: 6));
        Assert.False(limiter.TryAcquire(nowSeconds: 3, cost: 1));
    }
}
