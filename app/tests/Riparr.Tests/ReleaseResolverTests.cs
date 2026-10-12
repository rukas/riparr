using Riparr.Core.Abstractions;
using Riparr.Core.Models;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

// Offline tests for the resolver waterfall (content hash -> UPC -> label)
// using fakes, so the tier ordering and fall-through are pinned without touching the network.
public class ReleaseResolverTests
{
    private static ReleaseResult DiscDbRelease(string title) => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = title, Year = 1971, Type = "Movie" },
        Release = new DiscDbRelease { FullTitle = $"{title} (1971)" },
    };

    [Fact]
    public async Task ContentHashTierWins_AndShortCircuits()
    {
        var discDb = new FakeDiscDb { ByContentHash = _ => DiscDbRelease("ByHash") };
        var resolver = new ReleaseResolver(discDb);

        var result = await resolver.ResolveAsync("UPC1", new DiscInfo { ContentHash = "H" });

        Assert.Equal(ReleaseSource.DiscDb, result!.Source);
        Assert.Equal("ByHash", result.MediaItem!.Title);
        Assert.False(discDb.UpcCalled); // content-hash hit means UPC is never queried
    }

    [Fact]
    public async Task ContentHashTierWins_WithNoUpcAtAll()
    {
        var discDb = new FakeDiscDb { ByContentHash = _ => DiscDbRelease("ByHash") };
        var resolver = new ReleaseResolver(discDb);

        var result = await resolver.ResolveAsync(upc: null, new DiscInfo { ContentHash = "H" });

        Assert.Equal(ReleaseSource.DiscDb, result!.Source);
        Assert.Equal("ByHash", result.MediaItem!.Title);
    }

    [Fact]
    public async Task StructurePseudoHash_IsNeverSentToDiscDb()
    {
        var discDb = new FakeDiscDb { ByContentHash = _ => DiscDbRelease("ShouldNotHappen") };
        var resolver = new ReleaseResolver(discDb);

        var result = await resolver.ResolveAsync(upc: null, new DiscInfo { ContentHash = "mkv:ABC123" });

        Assert.False(discDb.ContentHashCalled); // mkv: pseudo-hash can never be in DiscDB
        Assert.Null(result); // nothing else to resolve against
    }

    [Fact]
    public async Task FallsThroughToUpc_WhenContentHashMisses()
    {
        var discDb = new FakeDiscDb { ByUpc = _ => DiscDbRelease("ByUpc") };
        var resolver = new ReleaseResolver(discDb);

        var result = await resolver.ResolveAsync("UPC1", new DiscInfo { ContentHash = "H" });

        Assert.Equal("ByUpc", result!.MediaItem!.Title);
    }

    [Fact]
    public async Task FallsBackToLabel_WhenEverythingElseMisses()
    {
        var resolver = new ReleaseResolver(new FakeDiscDb());

        var result = await resolver.ResolveAsync("UPC1", new DiscInfo { Name = "MY_DISC_LABEL" });

        Assert.Equal(ReleaseSource.Label, result!.Source);
        Assert.Equal("MY_DISC_LABEL", result.MediaItem!.Title);
        Assert.Equal("MY_DISC_LABEL (Label)", result.Release!.FullTitle);
        Assert.Equal("LABEL-MY_DISC_LABEL", result.Release.Asin);
    }

    [Fact]
    public async Task ReturnsNull_WhenNothingResolvesAndNoLabel()
    {
        var resolver = new ReleaseResolver(new FakeDiscDb());

        var result = await resolver.ResolveAsync("UPC1", new DiscInfo());

        Assert.Null(result);
    }

    private sealed class FakeDiscDb : IDiscDbClient
    {
        public Func<string, ReleaseResult?>? ByContentHash { get; init; }
        public Func<string, ReleaseResult?>? ByUpc { get; init; }
        public Func<string, ReleaseResult?>? ByAsin { get; init; }
        public bool UpcCalled { get; private set; }
        public bool ContentHashCalled { get; private set; }

        public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default)
        {
            ContentHashCalled = true;
            return Task.FromResult(ByContentHash?.Invoke(contentHash));
        }

        public Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default)
        {
            UpcCalled = true;
            return Task.FromResult(ByUpc?.Invoke(upc));
        }

        public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) =>
            Task.FromResult(ByAsin?.Invoke(asin));
    }
}
