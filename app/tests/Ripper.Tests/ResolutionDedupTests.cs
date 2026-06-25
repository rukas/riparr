using Ripper.Core.Matching;
using Ripper.Core.Models;

namespace Ripper.Tests;

// Combo-pack (multi-resolution) cases from Tests/Test-TitleMapping.ps1: detection plus the
// HighestOnly / Both main-feature policies.
public class ResolutionDedupTests
{
    // A fresh 4K + Blu-ray combo release each time so per-test state never leaks.
    private static ReleaseResult NewComboRelease() => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = "Combo Movie", Year = 2019, Type = "Movie" },
        Release = new DiscDbRelease
        {
            FullTitle = "Combo Movie (2019)",
            Asin = "C",
            Discs =
            [
                new DiscDbDisc { Index = 0, ContentHash = "C4K", Format = "4K UHD", Titles =
                [
                    new DiscDbTitle { Index = 0, HasItem = true, ItemType = "MainMovie", SourceFile = "00800.mpls", Duration = "2:00:00", Id = "100", Item = new DiscDbItem { Title = "Combo Movie", Type = "MainMovie" } },
                ] },
                new DiscDbDisc { Index = 1, ContentHash = "CBD", Format = "Blu-ray", Titles =
                [
                    new DiscDbTitle { Index = 0, HasItem = true, ItemType = "MainMovie", SourceFile = "00800.mpls", Duration = "2:00:00", Id = "101", Item = new DiscDbItem { Title = "Combo Movie", Type = "MainMovie" } },
                    new DiscDbTitle { Index = 1, HasItem = true, ItemType = "Trailer", SourceFile = "00801.mpls", Duration = "0:02:00", Id = "102", Item = new DiscDbItem { Title = "Teaser", Type = "Trailer" } },
                ] },
            ],
        },
    };

    private static DiscInfo Disc4K() => new()
    {
        ContentHash = "nohash",
        Titles = [new LocalTitle { Index = 0, SourceFile = "00800.mpls", Duration = "2:00:00", Size = 9 }],
    };

    private static DiscInfo DiscBd() => new()
    {
        ContentHash = "nohash",
        Titles =
        [
            new LocalTitle { Index = 0, SourceFile = "00800.mpls", Duration = "2:00:00", Size = 9 },
            new LocalTitle { Index = 1, SourceFile = "00801.mpls", Duration = "0:02:00", Size = 1 },
        ],
    };

    [Fact]
    public void Detects_DifferingResolutionsAsDuplicate()
    {
        var dup = ResolutionRanker.DetectMainFeatureDuplication(NewComboRelease());

        Assert.NotNull(dup);
        Assert.Equal(3, dup.MaxRank); // 4K is rank 3
    }

    [Fact]
    public void Detects_SameResolutionDiscsAreNotFlagged()
    {
        var sameRes = NewComboRelease();
        sameRes.Release!.Discs[0].Format = "Blu-ray";

        Assert.Null(ResolutionRanker.DetectMainFeatureDuplication(sameRes));
    }

    [Fact]
    public void Detects_SingleDiscNotFlagged()
    {
        var single = NewComboRelease();
        single.Release!.Discs = [single.Release.Discs[0]];

        Assert.Null(ResolutionRanker.DetectMainFeatureDuplication(single));
    }

    [Fact]
    public void HighestOnly_BluRayDropsDuplicateMainKeepsTrailer()
    {
        var result = TitleMapper.GetDiscTitleMapping(DiscBd(), NewComboRelease(), discIndex: 1, MainFeaturePolicy.HighestOnly, mainFeatureMaxRank: 3);

        Assert.Single(result.Titles);
        Assert.Equal("Teaser-trailer", result.Titles[0].FileName);
    }

    [Fact]
    public void HighestOnly_FourKKeepsMainUntagged()
    {
        var result = TitleMapper.GetDiscTitleMapping(Disc4K(), NewComboRelease(), discIndex: 0, MainFeaturePolicy.HighestOnly, mainFeatureMaxRank: 3);

        Assert.Single(result.Titles);
        Assert.Equal("Combo Movie (2019)", result.Titles[0].FileName);
    }

    [Fact]
    public void Both_FourKMainTagged4K()
    {
        var result = TitleMapper.GetDiscTitleMapping(Disc4K(), NewComboRelease(), discIndex: 0, MainFeaturePolicy.Both, mainFeatureMaxRank: 3);

        Assert.Equal("Combo Movie (2019) {edition-4K}", result.Titles[0].FileName);
    }

    [Fact]
    public void Both_BluRayMainTagged1080pTrailerUnaffected()
    {
        var result = TitleMapper.GetDiscTitleMapping(DiscBd(), NewComboRelease(), discIndex: 1, MainFeaturePolicy.Both, mainFeatureMaxRank: 3);

        var main = result.Titles.Single(t => t.SourceFile == "00800.mpls");
        var trailer = result.Titles.Single(t => t.SourceFile == "00801.mpls");
        Assert.Equal("Combo Movie (2019) {edition-1080p}", main.FileName);
        Assert.Equal("Teaser-trailer", trailer.FileName);
    }
}
