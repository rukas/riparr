using Riparr.Core.Matching;
using Riparr.Core.Models;

namespace Riparr.Tests;

// End-to-end port of Tests/Test-TitleMapping.ps1: drives TitleMapper.GetDiscTitleMapping (which
// exercises the matcher, the Plex namer, the sanitizer, and the resolution-dedup policy together).
public class PlexNamerTests
{
    // --- Movie disc: main feature + a trailer, local titles in reverse index order ---
    [Fact]
    public void MovieWithTrailer_NamesAndMatchesBySourceFile()
    {
        var release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            MediaItem = new DiscDbMediaItem { Title = "Rocketman", Year = 2019, Type = "Movie" },
            Release = new DiscDbRelease
            {
                FullTitle = "Rocketman (2019) 4K",
                Asin = "X",
                Discs =
                [
                    new DiscDbDisc { Index = 0, ContentHash = "H1", Titles =
                    [
                        new DiscDbTitle { Index = 0, HasItem = true, ItemType = "MainMovie", SourceFile = "00800.mpls", SegmentMap = "1", Duration = "1:55:00", Id = 1, Item = new DiscDbItem { Title = "Rocketman", Type = "MainMovie" } },
                        new DiscDbTitle { Index = 1, HasItem = true, ItemType = "Trailer", SourceFile = "00801.mpls", SegmentMap = "9", Duration = "0:02:00", Id = 2, Item = new DiscDbItem { Title = "Teaser", Type = "Trailer" } },
                    ] },
                ],
            },
        };
        var disc = new DiscInfo
        {
            ContentHash = "nohash",
            Titles =
            [
                new LocalTitle { Index = 0, SourceFile = "00801.mpls", SegmentMap = "9", Duration = "0:02:00", Size = 1 },
                new LocalTitle { Index = 1, SourceFile = "00800.mpls", SegmentMap = "1", Duration = "1:55:00", Size = 2 },
            ],
        };

        var result = TitleMapper.GetDiscTitleMapping(disc, release, 0);

        Assert.Equal("DiscDB", result.Source);
        Assert.Equal(2, result.Titles.Count);

        var main = result.Titles.Single(t => t.SourceFile == "00800.mpls");
        var trailer = result.Titles.Single(t => t.SourceFile == "00801.mpls");
        Assert.Equal("Rocketman (2019)", main.FileName);
        Assert.Equal(1, main.Index); // matched local idx 1 by SourceFile despite reversed order
        Assert.Equal("Teaser-trailer", trailer.FileName);
    }

    // --- TV disc: two episodes ---
    [Fact]
    public void TvDisc_NamesEpisodesSxxExx()
    {
        var release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            MediaItem = new DiscDbMediaItem { Title = "Some Show", Year = 2020, Type = "Series" },
            Release = new DiscDbRelease
            {
                FullTitle = "Some Show S1",
                Asin = "Y",
                Discs =
                [
                    new DiscDbDisc { Index = 0, ContentHash = "H2", Titles =
                    [
                        new DiscDbTitle { Index = 0, HasItem = true, ItemType = "episode", SourceFile = "1.mpls", Duration = "0:42:00", Id = 10, Item = new DiscDbItem { Title = "Pilot", Type = "episode", Season = 1, Episode = 1 } },
                        new DiscDbTitle { Index = 1, HasItem = true, ItemType = "episode", SourceFile = "2.mpls", Duration = "0:43:00", Id = 11, Item = new DiscDbItem { Title = "Second", Type = "episode", Season = 1, Episode = 2 } },
                    ] },
                ],
            },
        };
        var disc = new DiscInfo
        {
            ContentHash = "nohash",
            Titles =
            [
                new LocalTitle { Index = 0, SourceFile = "1.mpls", Duration = "0:42:00", Size = 1 },
                new LocalTitle { Index = 1, SourceFile = "2.mpls", Duration = "0:43:00", Size = 2 },
            ],
        };

        var result = TitleMapper.GetDiscTitleMapping(disc, release, 0);

        Assert.Equal(2, result.Titles.Count);
        var ep1 = result.Titles.Single(t => t.SourceFile == "1.mpls");
        // Library layout: episodes land in a season sub-folder, Sonarr-style ` - SxxExx - ` filename.
        Assert.Equal("Season 01/Some Show - S01E01 - Pilot", ep1.FileName);
    }

    // --- Illegal filename characters in the title are sanitized ---
    [Fact]
    public void IllegalCharactersAreSanitizedOutOfFilename()
    {
        var release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            MediaItem = new DiscDbMediaItem { Title = "Sci-Fi: A/B*Test?", Year = 2021, Type = "Movie" },
            Release = new DiscDbRelease
            {
                FullTitle = "x",
                Asin = "Z",
                Discs =
                [
                    new DiscDbDisc { Index = 0, ContentHash = "H3", Titles =
                    [
                        new DiscDbTitle { Index = 0, HasItem = true, ItemType = "MainMovie", SourceFile = "0.mpls", Duration = "1:30:00", Id = 20, Item = new DiscDbItem { Title = "Sci-Fi: A/B*Test?", Type = "MainMovie" } },
                    ] },
                ],
            },
        };
        var disc = new DiscInfo
        {
            ContentHash = "nohash",
            Titles = [new LocalTitle { Index = 0, SourceFile = "0.mpls", Duration = "1:30:00", Size = 1 }],
        };

        var result = TitleMapper.GetDiscTitleMapping(disc, release, 0);

        Assert.DoesNotContain(result.Titles[0].FileName, c => "\\/:*?\"<>|".Contains(c));
    }

    [Fact]
    public void NoReleaseYieldsGenericNamesAndNullMatchedDisc()
    {
        var disc = new DiscInfo
        {
            Titles = [new LocalTitle { Index = 0, Size = 5 }, new LocalTitle { Index = 1, Size = 6 }],
        };

        var result = TitleMapper.GetDiscTitleMapping(disc, releaseData: null, discIndex: 3);

        Assert.Equal("Generic", result.Source);
        Assert.Null(result.MatchedDiscIndex);
        Assert.Equal("Title_00", result.Titles[0].FileName);
        Assert.Equal("Title_01", result.Titles[1].FileName);
    }
}
