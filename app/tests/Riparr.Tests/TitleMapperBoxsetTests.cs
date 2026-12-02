using Riparr.Core.Matching;
using Riparr.Core.Models;

namespace Riparr.Tests;

// Box-set cases: a release carrying several different movies, each of which must land in its own
// "Movie (Year)" library folder (title paths lead with the folder; the rip base dir is the root).
public class TitleMapperBoxsetTests
{
    // "Daddy's Home 2-Movie Collection": one shared Blu-ray with both features + a trailer,
    // plus a DVD of each movie - so each movie exists at two resolutions across discs.
    // Movie titles deliberately share a prefix to exercise longest-first attribution.
    private static ReleaseResult NewBoxset() => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = "Daddy's Home", Year = 2015, Type = "Movie" },
        MediaItems =
        [
            new DiscDbMediaItem { Title = "Daddy's Home", Year = 2015, Type = "Movie" },
            new DiscDbMediaItem { Title = "Daddy's Home 2", Year = 2017, Type = "Movie" },
        ],
        Release = new DiscDbRelease
        {
            Title = "Daddy's Home 2-Movie Collection",
            FullTitle = "Daddy's Home 2-Movie Collection (2018)",
            Boxset = new DiscDbBoxset { Title = "Daddy's Home 2-Movie Collection", Type = "Boxset" },
            Discs =
            [
                new DiscDbDisc { Index = 0, ContentHash = "BD", Format = "Blu-ray", Titles =
                [
                    new DiscDbTitle { Index = 0, HasItem = true, ItemType = "MainMovie", SourceFile = "00800.mpls", Duration = "1:36:00", Id = 1, Item = new DiscDbItem { Title = "Daddy's Home", Type = "MainMovie" } },
                    new DiscDbTitle { Index = 1, HasItem = true, ItemType = "MainMovie", SourceFile = "00801.mpls", Duration = "1:40:00", Id = 2, Item = new DiscDbItem { Title = "Daddy's Home 2", Type = "MainMovie" } },
                    new DiscDbTitle { Index = 2, HasItem = true, ItemType = "Trailer", SourceFile = "00802.mpls", Duration = "0:02:00", Id = 3, Item = new DiscDbItem { Title = "Mystery Teaser", Type = "Trailer" } },
                ] },
                new DiscDbDisc { Index = 1, ContentHash = "DVD1", Format = "DVD", Titles =
                [
                    new DiscDbTitle { Index = 0, HasItem = true, ItemType = "MainMovie", SourceFile = "VTS_01_1.VOB", Duration = "1:36:00", Id = 4, Item = new DiscDbItem { Title = "Daddy's Home", Type = "MainMovie" } },
                    new DiscDbTitle { Index = 1, HasItem = true, ItemType = "Extra", SourceFile = "VTS_02_1.VOB", Duration = "0:10:00", Id = 5, Item = new DiscDbItem { Title = "Gag Reel", Type = "Extra" } },
                ] },
            ],
        },
    };

    private static DiscInfo SharedBd() => new()
    {
        ContentHash = "BD",
        Titles =
        [
            new LocalTitle { Index = 0, SourceFile = "00800.mpls", Duration = "1:36:00", Size = 9 },
            new LocalTitle { Index = 1, SourceFile = "00801.mpls", Duration = "1:40:00", Size = 9 },
            new LocalTitle { Index = 2, SourceFile = "00802.mpls", Duration = "0:02:00", Size = 1 },
        ],
    };

    private static DiscInfo Dvd1() => new()
    {
        ContentHash = "DVD1",
        Titles =
        [
            new LocalTitle { Index = 0, SourceFile = "VTS_01_1.VOB", Duration = "1:36:00", Size = 5 },
            new LocalTitle { Index = 1, SourceFile = "VTS_02_1.VOB", Duration = "0:10:00", Size = 1 },
        ],
    };

    [Fact]
    public void IsBoxset_RequiresMultipleMediaItems()
    {
        Assert.True(NewBoxset().IsBoxset);

        // TheDiscDB leaves release.boxset null on the mediaItems→releases path, so multiple
        // matched media items alone must flag the boxset (with or without the boxset object).
        var noBoxsetObject = NewBoxset();
        noBoxsetObject.Release!.Boxset = null;
        Assert.True(noBoxsetObject.IsBoxset);

        var single = NewBoxset();
        single.MediaItems.RemoveAt(1);
        Assert.False(single.IsBoxset);
    }

    [Fact]
    public void SharedDisc_EachMovieGetsItsOwnFolder()
    {
        var result = TitleMapper.GetDiscTitleMapping(SharedBd(), NewBoxset(), discIndex: 0);

        Assert.True(result.IsBoxset);
        var t0 = result.Titles.Single(t => t.SourceFile == "00800.mpls");
        var t1 = result.Titles.Single(t => t.SourceFile == "00801.mpls");
        Assert.Equal("Daddy's Home (2015)", t0.MovieFolder);
        Assert.Equal("Daddy's Home (2015)", t0.FileName);
        Assert.Equal("Daddy's Home 2 (2017)", t1.MovieFolder);
        Assert.Equal("Daddy's Home 2 (2017)", t1.FileName);
    }

    [Fact]
    public void TwoMoviesOnOneDisc_AreNotTreatedAsEditions()
    {
        var result = TitleMapper.GetDiscTitleMapping(SharedBd(), NewBoxset(), discIndex: 0);

        // Neither feature is a "cut" of the other, so no {edition-…} tags appear.
        Assert.DoesNotContain(result.Titles, t => t.FileName.Contains("{edition-"));
    }

    [Fact]
    public void SharedDisc_UnattributableExtraFallsBackToBoxsetFolder()
    {
        var result = TitleMapper.GetDiscTitleMapping(SharedBd(), NewBoxset(), discIndex: 0);

        var trailer = result.Titles.Single(t => t.SourceFile == "00802.mpls");
        Assert.Equal("Daddy's Home 2-Movie Collection", trailer.MovieFolder);
        Assert.Equal("Mystery Teaser-trailer", trailer.FileName);
    }

    [Fact]
    public void SingleMovieDisc_ExtraFollowsThatDiscsMovie()
    {
        var result = TitleMapper.GetDiscTitleMapping(Dvd1(), NewBoxset(), discIndex: 1);

        var extra = result.Titles.Single(t => t.SourceFile == "VTS_02_1.VOB");
        Assert.Equal("Daddy's Home (2015)", extra.MovieFolder);
        Assert.Equal("Gag Reel-other", extra.FileName);
    }

    [Fact]
    public void ResolutionDedup_RunsPerMovie_NotPerRelease()
    {
        // The DVD's main feature is a lower-res duplicate of the shared BD copy of the same movie:
        // HighestOnly drops it, but keeps that disc's extra.
        var result = TitleMapper.GetDiscTitleMapping(
            Dvd1(), NewBoxset(), discIndex: 1, MainFeaturePolicy.HighestOnly, mainFeatureMaxRank: 2);

        Assert.Single(result.Titles);
        Assert.Equal("Daddy's Home (2015)", result.Titles[0].MovieFolder);
        Assert.Equal("Gag Reel-other", result.Titles[0].FileName);
    }

    [Fact]
    public void UnattributableMainMovie_WarnsAndFallsBackToBoxsetFolder()
    {
        var boxset = NewBoxset();
        boxset.Release!.Discs[0].Titles[0].Item!.Title = "Totally Different Movie";

        var result = TitleMapper.GetDiscTitleMapping(SharedBd(), boxset, discIndex: 0);

        var main = result.Titles.Single(t => t.SourceFile == "00800.mpls");
        Assert.Equal("Daddy's Home 2-Movie Collection", main.MovieFolder);
        Assert.Contains(result.Warnings, w => w.Contains("Totally Different Movie"));
    }

    [Fact]
    public void CutParenthetical_AttributesToTheRightMovieWithEditionTag()
    {
        var boxset = NewBoxset();
        // The shared disc carries two cuts of movie 2 alongside movie 1.
        boxset.Release!.Discs[0].Titles[2] = new DiscDbTitle
        {
            Index = 2, HasItem = true, ItemType = "MainMovie", SourceFile = "00802.mpls",
            Duration = "0:02:00", Id = 6,
            Item = new DiscDbItem { Title = "Daddy's Home 2 (Extended)", Type = "MainMovie" },
        };

        var result = TitleMapper.GetDiscTitleMapping(SharedBd(), boxset, discIndex: 0);

        var extended = result.Titles.Single(t => t.SourceFile == "00802.mpls");
        var theatrical = result.Titles.Single(t => t.SourceFile == "00801.mpls");
        var movie1 = result.Titles.Single(t => t.SourceFile == "00800.mpls");
        Assert.Equal("Daddy's Home 2 (2017)", extended.MovieFolder);
        Assert.Equal("Daddy's Home 2 (2017) {edition-Extended}", extended.FileName);
        Assert.Equal("Daddy's Home 2 (2017)", theatrical.FileName);
        // Movie 1 has a single copy on this disc - no edition tag.
        Assert.Equal("Daddy's Home (2015)", movie1.FileName);
        Assert.Equal("Daddy's Home (2015)", movie1.MovieFolder);
    }

    [Fact]
    public void SingleMovieRelease_PathsUnchanged()
    {
        // Regression: a non-boxset release keeps bare (folder-less) title paths.
        var single = NewBoxset();
        single.Release!.Boxset = null;
        single.MediaItems.Clear();

        var result = TitleMapper.GetDiscTitleMapping(Dvd1(), single, discIndex: 1);

        Assert.False(result.IsBoxset);
        var main = result.Titles.Single(t => t.SourceFile == "VTS_01_1.VOB");
        Assert.Equal("Daddy's Home (2015)", main.FileName);
        Assert.Null(main.MovieFolder);
    }
}
