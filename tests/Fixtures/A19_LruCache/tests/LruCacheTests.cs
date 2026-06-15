namespace A19_LruCache.Tests;

public class LruCacheTests
{
    [Fact]
    public void EvictsLeastRecentlyUsedAfterAccessRefreshesRecency()
    {
        var cache = new LruCache(capacity: 2);
        cache.Put("A", 1);
        cache.Put("B", 2);
        cache.TryGet("A", out _);
        cache.Put("C", 3);

        Assert.True(cache.Contains("A"));
        Assert.False(cache.Contains("B"));
        Assert.True(cache.Contains("C"));
    }
}
