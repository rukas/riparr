using Riparr.Core.Configuration;
using Riparr.Core.Evidence;
using Riparr.Core.Models;
using Riparr.Infrastructure.Mock;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

// End-to-end through the real ScanService + ReleaseResolver + TitleMapper, but with the mock
// drive/MakeMKV/DiscDB services — i.e. exactly what mock mode runs in the Web app.
public class MockScanPipelineTests
{
    private static ScanService BuildScanService(MockFixtureProvider provider, RiparrOptions options)
    {
        var drives = new MockDriveService(provider);
        var makeMkv = new MockMakeMkvClient(provider, TestOptionsMonitor.Of(options));
        var resolver = new ReleaseResolver(new MockDiscDbClient(provider));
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
    public async Task ScanAttachesPlaylistGraphRolesAndBluRayLabels()
    {
        // Two featurettes, a play-all of both, and a bare clip title duplicating the first one.
        var fixture = new MockFixture(
            [new MockDriveFixture(0, "D:", "Mock BD", new MockDiscFixture("GRAPH_DISC", "",
                [
                    new MockTitleFixture(0, "1:40:00", "20 GB", 20_000_000_000, "00080.mpls", 20, "662", Comment: "SEG FPL_MainFeature"),
                    new MockTitleFixture(1, "0:07:47", "1 GB", 1_000_000_000, "00176.mpls", 1, "677,682", Comment: "SF_SPEC_01"),
                    new MockTitleFixture(2, "0:06:59", "1 GB", 900_000_000, "00178.mpls", 1, "678,682", Comment: "SF_SPEC_02"),
                    new MockTitleFixture(3, "0:14:50", "2 GB", 1_900_000_000, "00421.mpls", 2, "677,678,682", Comment: "SF_SPEC_PlayAll"),
                    new MockTitleFixture(4, "0:07:43", "1 GB", 990_000_000, "00677.m2ts", 0, "677"),
                ],
                [new MockFileFixture("BDMV/STREAM/00662.m2ts", 20_000_000_000)]))],
            MatchEnabled: false);
        var (provider, options) = MockTestHelpers.ProviderFor(fixture);

        var result = await BuildScanService(provider, options).ScanAsync(driveIndex: 0, upc: null);

        TitleRoleKind Kind(int i) => result.Titles.Single(t => t.LocalIndex == i).Role!.Kind;
        Assert.Equal(TitleRoleKind.Distinct, Kind(0));
        Assert.Equal(TitleRoleKind.Distinct, Kind(1));
        Assert.Equal(TitleRoleKind.PlayAll, Kind(3));
        Assert.Equal(TitleRoleKind.Duplicate, Kind(4));
        Assert.Equal("SF_SPEC_PlayAll", result.Titles.Single(t => t.LocalIndex == 3).Comment);
        Assert.Null(result.Titles.Single(t => t.LocalIndex == 4).Comment);
    }

    [Fact]
    public async Task ScansCarryRolesAndLabelsEvenWithTheirDisplaySwitchedOff()
    {
        var fixture = new MockFixture(
            [new MockDriveFixture(0, "D:", "Mock BD", new MockDiscFixture("GRAPH_DISC", "",
                [
                    // As on the real disc: the playlist is the clip plus a 4-second outro clip.
                    new MockTitleFixture(0, "0:07:47", "1 GB", 1_000_000_000, "00176.mpls", 1, "677,676", Comment: "SF_SPEC_01"),
                    new MockTitleFixture(1, "0:07:43", "1 GB", 990_000_000, "00677.m2ts", 0, "677"),
                ],
                [new MockFileFixture("BDMV/STREAM/00677.m2ts", 1_000_000_000)]))],
            MatchEnabled: false);
        var (provider, options) = MockTestHelpers.ProviderFor(fixture);
        options.Features.PlaylistGraph = false;
        options.Features.DiscHints = false;

        var result = await BuildScanService(provider, options).ScanAsync(driveIndex: 0, upc: null);

        // The Review screen hides them; the data stays so switching back on needs no rescan.
        Assert.Equal(TitleRoleKind.Duplicate, result.Titles.Single(t => t.LocalIndex == 1).Role!.Kind);
        Assert.Equal("SF_SPEC_01", result.Titles.Single(t => t.LocalIndex == 0).Comment);
    }

    [Fact]
    public async Task BoxsetFixtureRoutesEachMovieToItsOwnFolder()
    {
        var (provider, options) = MockTestHelpers.ProviderFor(BoxsetFixture());
        var scan = BuildScanService(provider, options);

        var result = await scan.ScanAsync(driveIndex: 0, upc: null);

        Assert.True(result.IsBoxset);
        // Headline shows the set, not one movie of it; the TMDB id is ambiguous so it's dropped.
        Assert.Equal("Two Movie Collection", result.MediaTitle);
        Assert.Null(result.TmdbId);
        // Each feature carries its own library folder alongside its bare filename.
        var first = result.Titles.Single(t => t.LocalIndex == 0);
        var second = result.Titles.Single(t => t.LocalIndex == 1);
        Assert.Equal("First Film (2001)", first.MovieFolder);
        Assert.Equal("First Film (2001)", first.ResolvedName);
        Assert.Equal("Second Film (2003)", second.MovieFolder);
        Assert.Equal("Second Film (2003)", second.ResolvedName);
    }

    // One shared disc carrying two different movies (the "Daddy's Home 1 & 2" shape), with the
    // multiple media items a box-set release resolves to.
    private static MockFixture BoxsetFixture()
    {
        var baseFixture = MockTestHelpers.SampleFixture(matchEnabled: true);
        var release = baseFixture.DiscDbMatch!;
        var movie1 = new DiscDbMediaItem { Title = "First Film", Year = 2001, Type = "Movie", Externalids = new DiscDbExternalIds { Tmdb = "1" } };
        var movie2 = new DiscDbMediaItem { Title = "Second Film", Year = 2003, Type = "Movie", Externalids = new DiscDbExternalIds { Tmdb = "2" } };

        release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            MediaItem = movie1,
            MediaItems = [movie1, movie2],
            Release = new DiscDbRelease
            {
                Title = "Two Movie Collection",
                FullTitle = "Two Movie Collection (2005)",
                Upc = release.Release!.Upc,
                Discs =
                [
                    new DiscDbDisc
                    {
                        Index = 0,
                        ContentHash = release.Release.Discs[0].ContentHash,
                        Titles =
                        [
                            new DiscDbTitle
                            {
                                Index = 0, Duration = "1:30:00", ItemType = "MainMovie", Description = "First Film",
                                HasItem = true, Item = new DiscDbItem { Title = "First Film", Type = "MainMovie" },
                            },
                            new DiscDbTitle
                            {
                                Index = 1, Duration = "0:05:00", ItemType = "MainMovie", Description = "Second Film",
                                HasItem = true, Item = new DiscDbItem { Title = "Second Film", Type = "MainMovie" },
                            },
                        ],
                    },
                ],
            },
        };

        return baseFixture with { DiscDbMatch = release };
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
