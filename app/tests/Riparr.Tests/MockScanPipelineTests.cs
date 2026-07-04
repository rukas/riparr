using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Infrastructure.Mock;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

// End-to-end through the real ScanService + ReleaseResolver + TitleMapper, but with the mock
// drive/MakeMKV/DiscDB/Amazon services — i.e. exactly what mock mode runs in the Web app.
public class MockScanPipelineTests
{
    private static ScanService BuildScanService(MockFixtureProvider provider, RiparrOptions options)
    {
        var drives = new MockDriveService(provider);
        var makeMkv = new MockMakeMkvClient(provider, TestOptionsMonitor.Of(options));
        var resolver = new ReleaseResolver(new MockDiscDbClient(provider), new MockAmazonScraper(), drives);
        return new ScanService(drives, makeMkv, resolver, TestOptionsMonitor.Of(options));
    }

    [Fact]
    public async Task MatchedFixtureMapsMainFeatureToDiscDbRelease()
    {
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture(matchEnabled: true));
        var scan = BuildScanService(provider, options);

        var result = await scan.ScanAsync(driveIndex: 0, upc: null);

        Assert.Equal(ReleaseSource.DiscDb, result.Source);
        Assert.Equal("Test Movie", result.MediaTitle);
        // Track A: a DiscDB match is "identified" and carries the catalogued disc list for the checklist.
        Assert.True(result.Identified);
        Assert.NotEmpty(result.ReleaseDiscs ?? []);
        // The 90-minute feature maps to the catalogued MainMovie; the 5-minute title stays unmapped.
        var feature = result.Titles.Single(t => t.LocalIndex == 0);
        Assert.True(feature.IsMapped);
        Assert.NotNull(feature.ResolvedName);
        Assert.False(result.Titles.Single(t => t.LocalIndex == 1).IsMapped);
    }

    [Fact]
    public async Task UnmatchedFixtureFallsBackToLabelWithGenericTitles()
    {
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture(matchEnabled: false));
        var scan = BuildScanService(provider, options);

        var result = await scan.ScanAsync(driveIndex: 0, upc: null);

        Assert.Equal(ReleaseSource.Label, result.Source);
        // Track B: no DiscDB match → not identified, no catalogued disc list.
        Assert.False(result.Identified);
        Assert.Empty(result.ReleaseDiscs ?? []);
        Assert.All(result.Titles, t => Assert.False(t.IsMapped));
    }
}
