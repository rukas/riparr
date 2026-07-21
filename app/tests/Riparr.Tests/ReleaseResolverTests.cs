using Riparr.Core.Abstractions;
using Riparr.Core.Models;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

// Offline tests for the resolver waterfall (content hash -> UPC -> Amazon bridge/synthetic -> label)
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
        var resolver = new ReleaseResolver(discDb, new FakeAmazon(), new FakeDrives());

        var result = await resolver.ResolveAsync("UPC1", new DiscInfo { ContentHash = "H" }, 0);

        Assert.Equal(ReleaseSource.DiscDb, result!.Source);
        Assert.Equal("ByHash", result.MediaItem!.Title);
        Assert.False(discDb.UpcCalled); // content-hash hit means UPC is never queried
    }

    [Fact]
    public async Task ContentHashTierWins_WithNoUpcAtAll()
    {
        var discDb = new FakeDiscDb { ByContentHash = _ => DiscDbRelease("ByHash") };
        var resolver = new ReleaseResolver(discDb, new FakeAmazon(), new FakeDrives());

        var result = await resolver.ResolveAsync(upc: null, new DiscInfo { ContentHash = "H" }, 0);

        Assert.Equal(ReleaseSource.DiscDb, result!.Source);
        Assert.Equal("ByHash", result.MediaItem!.Title);
    }

    [Fact]
    public async Task StructurePseudoHash_IsNeverSentToDiscDb()
    {
        var discDb = new FakeDiscDb { ByContentHash = _ => DiscDbRelease("ShouldNotHappen") };
        var resolver = new ReleaseResolver(discDb, new FakeAmazon(), new FakeDrives());

        var result = await resolver.ResolveAsync(upc: null, new DiscInfo { ContentHash = "mkv:ABC123" }, 0);

        Assert.False(discDb.ContentHashCalled); // mkv: pseudo-hash can never be in DiscDB
        Assert.Null(result); // nothing else to resolve against
    }

    [Fact]
    public async Task FallsThroughToUpc_WhenContentHashMisses()
    {
        var discDb = new FakeDiscDb { ByUpc = _ => DiscDbRelease("ByUpc") };
        var resolver = new ReleaseResolver(discDb, new FakeAmazon(), new FakeDrives());

        var result = await resolver.ResolveAsync("UPC1", new DiscInfo { ContentHash = "H" }, 0);

        Assert.Equal("ByUpc", result!.MediaItem!.Title);
    }

    [Fact]
    public async Task AmazonBridgesToDiscDbByAsin_AndBackfillsCover()
    {
        var discDb = new FakeDiscDb
        {
            ByAsin = asin => asin == "ASIN9"
                ? new ReleaseResult { Source = ReleaseSource.DiscDb, MediaItem = new DiscDbMediaItem { Title = "Bridged" }, Release = new DiscDbRelease(), ImageUrl = null }
                : null,
        };
        var amazon = new FakeAmazon { Meta = new AmazonMetadata("ASIN9", "X", 2019, null, "http://img/amazon.jpg") };
        var resolver = new ReleaseResolver(discDb, amazon, new FakeDrives());

        var result = await resolver.ResolveAsync("UPC1", new DiscInfo(), 0);

        Assert.Equal(ReleaseSource.DiscDb, result!.Source);
        Assert.Equal("Bridged", result.MediaItem!.Title);
        Assert.Equal("http://img/amazon.jpg", result.ImageUrl); // backfilled from Amazon
    }

    [Fact]
    public async Task SyntheticAmazonRelease_UsesDriveFormatFallback()
    {
        var amazon = new FakeAmazon { Meta = new AmazonMetadata("ASIN9", "Some Movie", 2019, null, "http://img.jpg", "Unknown Format") };
        var drives = new FakeDrives { Structure = new DiscStructure(DiscMediaType.BluRay, []) };
        var resolver = new ReleaseResolver(new FakeDiscDb(), amazon, drives);

        var result = await resolver.ResolveAsync("UPC1", new DiscInfo(), 0);

        Assert.Equal(ReleaseSource.Amazon, result!.Source);
        Assert.Equal("Some Movie", result.MediaItem!.Title);
        Assert.Equal("2019-blu-ray", result.Release!.FullTitle); // format resolved from the disc
    }

    [Fact]
    public async Task FallsBackToLabel_WhenEverythingElseMisses()
    {
        var resolver = new ReleaseResolver(new FakeDiscDb(), new FakeAmazon(), new FakeDrives());

        var result = await resolver.ResolveAsync("UPC1", new DiscInfo { Name = "MY_DISC_LABEL" }, 0);

        Assert.Equal(ReleaseSource.Label, result!.Source);
        Assert.Equal("MY_DISC_LABEL", result.MediaItem!.Title);
        Assert.Equal("MY_DISC_LABEL (Label)", result.Release!.FullTitle);
        Assert.Equal("LABEL-MY_DISC_LABEL", result.Release.Asin);
    }

    [Fact]
    public async Task ReturnsNull_WhenNothingResolvesAndNoLabel()
    {
        var resolver = new ReleaseResolver(new FakeDiscDb(), new FakeAmazon(), new FakeDrives());

        var result = await resolver.ResolveAsync("UPC1", new DiscInfo(), 0);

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

    private sealed class FakeAmazon : IAmazonScraper
    {
        public AmazonMetadata? Meta { get; init; }
        public Task<AmazonMetadata?> LookupByUpcAsync(string upc, CancellationToken ct = default) =>
            Task.FromResult(Meta);
        public Task<AmazonMetadata?> LookupByAsinAsync(string asin, CancellationToken ct = default) =>
            Task.FromResult(Meta);
    }

    private sealed class FakeDrives : IDriveService
    {
        public DiscStructure? Structure { get; init; }
        public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OpticalDrive>>([]);
        public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
            Task.FromResult(Structure);
        public Task EjectAsync(int driveIndex, CancellationToken ct = default) => Task.CompletedTask;
    }
}
