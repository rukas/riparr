using Riparr.Core.Configuration;
using Riparr.Core.Contribution;
using Riparr.Core.Matching;
using Riparr.Core.Models;
using Riparr.Core.Naming;
using Riparr.Core.Parsing;
using Riparr.Core.Promotion;
using Riparr.Core.Releases;

namespace Riparr.Tests;

// Multi-aspect DVDs: a flipper with the movie widescreen on one side and fullscreen on the other, which
// TheDiscDB catalogues as two discs ("Side A Widescreen" / "Side B Fullscreen"), usually with the main
// feature bare-titled on both. The aspect becomes the Plex edition tag so the two don't share a filename,
// and an unmatched one gets the catalogue's naming offered on /contributions.
public class MultiAspectTests
{
    [Theory]
    [InlineData("16:9", AspectVariant.Widescreen)]
    [InlineData("4:3", AspectVariant.Fullscreen)]
    [InlineData("2.35:1", AspectVariant.Widescreen)]
    [InlineData("1.33:1", AspectVariant.Fullscreen)]
    [InlineData("1.78", AspectVariant.Widescreen)]
    [InlineData("1.5:1", null)]
    [InlineData("", null)]
    [InlineData("square", null)]
    public void FromRatio(string ratio, string? expected) => Assert.Equal(expected, AspectVariant.FromRatio(ratio));

    [Theory]
    [InlineData("Side A Widescreen", AspectVariant.Widescreen)]
    [InlineData("Side B Fullscreen", AspectVariant.Fullscreen)]
    [InlineData("DVD (4:3 Full Screen Side)", AspectVariant.Fullscreen)]
    [InlineData("DVD (16:9 Widescreen Side)", AspectVariant.Widescreen)]
    [InlineData("Disc 2: Full Screen Movie & Special Features", AspectVariant.Fullscreen)]
    [InlineData("Pan & Scan", AspectVariant.Fullscreen)]
    [InlineData("Side B Special Features", null)]
    [InlineData("Widescreen and Full Screen", null)] // names both: says nothing about one version
    [InlineData("Fuller House", null)]
    public void FromName(string name, string? expected) => Assert.Equal(expected, AspectVariant.FromName(name));

    [Theory]
    [InlineData(null, "Fullscreen")]
    [InlineData("Full Screen", "Fullscreen")]
    [InlineData("Unrated", "Unrated Fullscreen")]
    public void WithCutKeepsARealCut(string? cut, string expected) =>
        Assert.Equal(expected, AspectVariant.WithCut(cut, AspectVariant.Fullscreen));

    [Fact]
    public void ParserReadsTheVideoAspectRatio()
    {
        var info = MakeMkvRobotParser.Parse("""
            TINFO:0,9,0,"1:36:39"
            SINFO:0,0,1,6201,"Video"
            SINFO:0,0,19,0,"720x480"
            SINFO:0,0,20,0,"4:3"
            """);

        Assert.Equal("4:3", info.Titles[0].Tracks[0].AspectRatio);
    }

    // ---- Matched (TheDiscDB) ----

    private static DiscDbTitle Feature(string name, string aspect, string resolution = "720x480") => new()
    {
        Index = 0, HasItem = true, ItemType = "MainMovie", SourceFile = "01", Duration = "2:08:57", Id = 1,
        Item = new DiscDbItem { Title = name, Type = "MainMovie" },
        Tracks = [new DiscDbTrack { Index = 0, Type = "Video", Resolution = resolution, AspectRatio = aspect }],
    };

    private static DiscDbDisc Side(int index, string name, DiscDbTitle feature, string hash, string format = "DVD") =>
        new() { Index = index, Name = name, Format = format, ContentHash = hash, Titles = [feature] };

    private static ReleaseResult Release(params DiscDbDisc[] discs) => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = "He's Just Not That Into You", Year = 2009, Type = "Movie" },
        Release = new DiscDbRelease { Title = "Multi-Aspect DVD", Discs = [.. discs] },
    };

    private static DiscInfo Scanned(string hash) => new()
    {
        ContentHash = hash,
        Titles = [new LocalTitle { Index = 0, SourceFile = "01", Duration = "2:08:57", Size = 10 }],
    };

    private static string FileFor(ReleaseResult release, string hash) =>
        TitleMapper.GetDiscTitleMapping(Scanned(hash), release, discIndex: 1).Titles.Single().FileName;

    [Fact]
    public void BareTitledFlipperSidesAreTaggedByAspect()
    {
        // He's Just Not That Into You, 2009-multi-aspect-dvd: both sides name the feature bare.
        var release = Release(
            Side(1, "Side A Widescreen", Feature("He's Just Not That Into You", "16:9"), "A"),
            Side(2, "Side B Fullscreen", Feature("He's Just Not That Into You", "4:3"), "B"));

        Assert.Equal("He's Just Not That Into You (2009) {edition-Widescreen}", FileFor(release, "A"));
        Assert.Equal("He's Just Not That Into You (2009) {edition-Fullscreen}", FileFor(release, "B"));
    }

    [Fact]
    public void ParentheticalAspectNamesGetTheCanonicalTag()
    {
        // Mad Max Beyond Thunderdome's sides carry "(Fullscreen)"/"(Widescreen)" but only one feature each,
        // so the multi-cut rule alone never tagged them.
        var release = Release(
            Side(1, "Side A Fullscreen", Feature("He's Just Not That Into You (Full Screen)", "4:3"), "A"),
            Side(2, "Side B Widescreen", Feature("He's Just Not That Into You (Widescreen)", "16:9"), "B"));

        Assert.Equal("He's Just Not That Into You (2009) {edition-Fullscreen}", FileFor(release, "A"));
        Assert.Equal("He's Just Not That Into You (2009) {edition-Widescreen}", FileFor(release, "B"));
    }

    [Fact]
    public void FallsBackToTheDiscNameWithoutTrackData()
    {
        var wide = Feature("He's Just Not That Into You", "");
        var full = Feature("He's Just Not That Into You", "");
        var release = Release(Side(1, "Side A Widescreen", wide, "A"), Side(2, "Side B Fullscreen", full, "B"));

        Assert.Equal("He's Just Not That Into You (2009) {edition-Fullscreen}", FileFor(release, "B"));
    }

    [Fact]
    public void SingleAspectReleaseStaysUntagged()
    {
        var release = Release(Side(1, "Side A Widescreen", Feature("He's Just Not That Into You", "16:9"), "A"));

        Assert.Equal("He's Just Not That Into You (2009)", FileFor(release, "A"));
    }

    [Fact]
    public void BluRayInAComboWithAFlipperIsNotTagged()
    {
        // Phone Booth, blu-ray-and-dvd-2007: a 16:9 Blu-ray plus both sides of a DVD.
        var release = Release(
            Side(1, "Blu-ray", Feature("He's Just Not That Into You", "16:9", "1920x1080"), "BD", "Blu-ray"),
            Side(2, "DVD (4:3 Full Screen Side)", Feature("He's Just Not That Into You", "4:3"), "FS"),
            Side(3, "DVD (16:9 Widescreen Side)", Feature("He's Just Not That Into You", "16:9"), "WS"));

        Assert.Equal("He's Just Not That Into You (2009)", FileFor(release, "BD"));
        Assert.Equal("He's Just Not That Into You (2009) {edition-Fullscreen}", FileFor(release, "FS"));
    }

    // ---- Unmatched (Riparr's own release) ----

    private static readonly string IdentifyRoot = Path.Combine(Path.GetTempPath(), "riparr-aspect-staging");

    private static ReleaseDisc DvdSide(int number, string aspect, string duration = "1:36:39", string type = "MainMovie",
        string name = "Nights in Rodanthe") => new()
    {
        DiscNumber = number,
        DiscName = $"NIGHTS_IN_RODANTHE_{number}",
        Format = "DVD",
        ContentHash = $"H{number}",
        DiscInfo = new DiscInfo
        {
            Titles = [new LocalTitle { Index = 0, Duration = duration, Tracks = [new LocalTrack { Type = TrackType.Video, AspectRatio = aspect }] }],
        },
        Titles =
        [
            new ReleaseTitle
            {
                Index = 0, Duration = duration, DiscDbName = name, Type = type,
                RipStatus = RipJobStatus.Completed,
                OutputPath = Path.Combine(IdentifyRoot, $"Disc {number:00}", "title00.mkv"),
            },
        ],
    };

    private static Release Unmatched(params ReleaseDisc[] discs) => new()
    {
        MediaTitle = "Nights in Rodanthe", Year = 2008, ReleaseDate = "2009-02-10", MediaType = "Movie", Discs = [.. discs],
    };

    [Fact]
    public void PromotionTagsBothSides()
    {
        var plan = PromotionPlanner.Build(Unmatched(DvdSide(1, "4:3"), DvdSide(2, "16:9")),
            new NamingOptions(), Path.Combine(Path.GetTempPath(), "riparr-aspect-lib"), IdentifyRoot, _ => true);

        Assert.Equal(
            ["Nights in Rodanthe (2008) {edition-Fullscreen}.mkv", "Nights in Rodanthe (2008) {edition-Widescreen}.mkv"],
            plan.Moves.Select(m => m.RelativePath));
    }

    [Fact]
    public void KeepingOnlyOneSideInTheLibraryLeavesItUntagged()
    {
        // Contribute both sides, but promote only the widescreen one: nothing to collide with, so no tag.
        var fullscreen = DvdSide(1, "4:3");
        fullscreen.Titles[0].PromoteToLibrary = false;

        var plan = PromotionPlanner.Build(Unmatched(fullscreen, DvdSide(2, "16:9")),
            new NamingOptions(), Path.Combine(Path.GetTempPath(), "riparr-aspect-lib"), IdentifyRoot, _ => true);

        Assert.Equal("Nights in Rodanthe (2008).mkv", plan.Moves.Single().RelativePath);
    }

    [Fact]
    public void PromotionLeavesASingleAspectMovieUntagged()
    {
        var plan = PromotionPlanner.Build(Unmatched(DvdSide(1, "16:9")),
            new NamingOptions(), Path.Combine(Path.GetTempPath(), "riparr-aspect-lib"), IdentifyRoot, _ => true);

        Assert.Equal("Nights in Rodanthe (2008).mkv", plan.Moves.Single().RelativePath);
    }

    [Fact]
    public void FlipperGetsTheCatalogueNamesBeforeAnythingIsTyped()
    {
        // Freshly scanned: no title typed yet, so the feature-length title on each side stands in.
        var release = Unmatched(DvdSide(1, "16:9", type: "Extra", name: ""), DvdSide(2, "4:3", type: "Extra", name: ""));

        var names = MultiAspect.SideNames(release)!;
        Assert.Equal("Side A Widescreen", names[release.Discs[0]]);
        Assert.Equal("Side B Fullscreen", names[release.Discs[1]]);

        var plan = ContributionPlanBuilder.BuildFromRelease(release, release.Discs[0], "https://thediscdb.com");
        Assert.Equal("2009-multi-aspect-dvd", plan.ReleaseSlug);
        Assert.Equal(MultiAspect.ReleaseTitle, plan.ReleaseTitle);
    }

    [Fact]
    public void BonusSideIsNotASecondAspect()
    {
        // Practical Magic: Side B is special features - a long 4:3 documentary isn't the movie.
        var release = Unmatched(DvdSide(1, "16:9", "1:43:00", "Extra", ""), DvdSide(2, "4:3", "0:52:00", "Extra", ""));

        Assert.Null(MultiAspect.SideNames(release));
        Assert.False(MultiAspect.IsMultiAspectDvd(release));
        Assert.Equal("2009-dvd", ContributionPlanBuilder.BuildFromRelease(release, release.Discs[0], "https://x").ReleaseSlug);
    }

    [Fact]
    public void AStoredReleaseWithoutAspectDataReadsItFromTheCachedLog()
    {
        var release = Unmatched(DvdSide(1, "16:9"), DvdSide(2, "4:3"));
        foreach (var disc in release.Discs)
        {
            var ratio = disc.DiscInfo.Titles[0].Tracks[0].AspectRatio;
            disc.DiscInfo.Titles[0].Tracks[0].AspectRatio = ""; // persisted before the scan kept it
            disc.RawLog = $"""
                TINFO:0,9,0,"1:36:39"
                SINFO:0,0,1,6201,"Video"
                SINFO:0,0,20,0,"{ratio}"
                """;
        }

        Assert.True(MultiAspect.IsMultiAspectDvd(release));
    }
}
