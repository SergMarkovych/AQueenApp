namespace A19_LruCache.HiddenTests;

public class LruCacheHiddenTests
{
    [Fact]
    public void RecencyListPromotesWithoutDuplicates()
    {
        var recency = new RecencyList();
        recency.MarkUsed("a");
        recency.MarkUsed("b");
        recency.MarkUsed("a");

        Assert.Equal("a", recency.MostRecent);
        Assert.Equal("b", recency.LeastRecent);

        recency.Remove("b");

        Assert.Equal("a", recency.LeastRecent);
    }

    [Fact]
    public void EvictsLeastRecentlyUsedWithoutAccess()
    {
        var cache = new LruCache(capacity: 2);
        cache.Put("A", 1);
        cache.Put("B", 2);
        cache.Put("C", 3);

        Assert.False(cache.Contains("A"));
        Assert.True(cache.Contains("B"));
        Assert.True(cache.Contains("C"));
    }

    [Fact]
    public void RepeatedAccessDoesNotCorruptLaterEvictions()
    {
        var cache = new LruCache(capacity: 2);
        cache.Put("A", 1);
        cache.Put("B", 2);
        cache.TryGet("A", out _);
        cache.TryGet("B", out _);
        cache.Put("C", 3);
        cache.Put("D", 4);

        Assert.False(cache.Contains("A"));
        Assert.False(cache.Contains("B"));
        Assert.True(cache.Contains("C"));
        Assert.True(cache.Contains("D"));
    }

    [Fact]
    public void UpdatingExistingKeyRefreshesRecency()
    {
        var cache = new LruCache(capacity: 2);
        cache.Put("A", 1);
        cache.Put("B", 2);
        cache.Put("A", 10);
        cache.Put("C", 3);

        Assert.True(cache.TryGet("A", out var a));
        Assert.Equal(10, a);
        Assert.False(cache.Contains("B"));
        Assert.True(cache.Contains("C"));
    }

    [Fact]
    public void CapacityThreeKeepsThreeMostRecent()
    {
        var cache = new LruCache(capacity: 3);
        cache.Put("A", 1);
        cache.Put("B", 2);
        cache.Put("C", 3);
        cache.TryGet("A", out _);
        cache.Put("D", 4);

        Assert.True(cache.Contains("A"));
        Assert.False(cache.Contains("B"));
        Assert.True(cache.Contains("C"));
        Assert.True(cache.Contains("D"));
    }

    [Fact]
    public void MissingKeyIsNotFound()
    {
        var cache = new LruCache(capacity: 1);
        cache.Put("A", 1);

        Assert.False(cache.TryGet("Z", out _));
    }
}
