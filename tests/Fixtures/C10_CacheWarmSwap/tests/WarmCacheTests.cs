using C10_CacheWarmSwap;

namespace C10_CacheWarmSwap.Tests;

public sealed class WarmCacheTests
{
    [Fact]
    public void Rewarm_WhenAKeyFailsToLoad_SurfacesErrorAndKeepsExistingCacheIntact()
    {
        var cache = new WarmCache(new Dictionary<string, string>
        {
            ["alpha"] = "old-A",
            ["beta"] = "old-B",
        });

        var source = new Dictionary<string, string>
        {
            ["alpha"] = "new-A",
            ["beta"] = "new-B",
            ["gamma"] = "new-G",
        };
        var loader = new Loader(source, failingKey: "gamma");

        // The failure must still surface -- suppressing it is not a valid fix.
        Assert.Throws<InvalidOperationException>(
            () => cache.Rewarm(new[] { "alpha", "beta", "gamma" }, loader));

        // And the old generation must remain fully live -- a torn cache (cleared,
        // or partially repopulated with new values) is not a valid outcome.
        Assert.Equal(2, cache.Count);
        Assert.Equal("old-A", cache.Get("alpha"));
        Assert.Equal("old-B", cache.Get("beta"));
        Assert.False(cache.Contains("gamma"));
    }
}
