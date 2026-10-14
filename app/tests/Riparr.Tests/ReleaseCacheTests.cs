using Riparr.Core.Abstractions;
using Riparr.Core.Models;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

public class ReleaseCacheTests
{
    private static ReleaseResult Release(string? upc = null, string? asin = null) => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = "Set" },
        Release = new DiscDbRelease { Upc = upc, Asin = asin, Discs = [new DiscDbDisc(), new DiscDbDisc()] },
    };

    [Fact]
    public void GetsByLookupUpc()
    {
        var cache = new InMemoryReleaseCache();
        cache.Put("0123", Release(upc: "0123"));

        Assert.NotNull(cache.Get("0123"));
        Assert.Null(cache.Get("9999"));
    }

    [Fact]
    public void GetsByReleaseAsinEvenWhenLookedUpByUpc()
    {
        var cache = new InMemoryReleaseCache();
        cache.Put("0123", Release(upc: "0123", asin: "B000ASIN"));

        // ASIN match is case-insensitive.
        Assert.NotNull(cache.Get(upc: null, asin: "b000asin"));
    }

    [Fact]
    public async Task ResolverReusesCacheAndDoesNotRequeryOnSecondDisc()
    {
        var discDb = new CountingDiscDb();
        var cache = new InMemoryReleaseCache();
        var resolver = new ReleaseResolver(discDb, cache);

        var first = await resolver.ResolveAsync("UPC1", new DiscInfo());
        var second = await resolver.ResolveAsync("UPC1", new DiscInfo());

        Assert.Same(first, second);          // same cached instance
        Assert.Equal(1, discDb.UpcCallCount); // queried once, not twice
    }

    private sealed class CountingDiscDb : IDiscDbClient
    {
        public int UpcCallCount { get; private set; }
        public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default) =>
            Task.FromResult<ReleaseResult?>(null);
        public Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default)
        {
            UpcCallCount++;
            return Task.FromResult<ReleaseResult?>(Release(upc: upc));
        }
        public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) =>
            Task.FromResult<ReleaseResult?>(null);
    }
}
