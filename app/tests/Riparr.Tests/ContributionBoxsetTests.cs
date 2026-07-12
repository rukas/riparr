using Riparr.Core.Contribution;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Tests;

// Automated boxset contribution planning: per-movie identity (own TMDB id) + boxsetId linking,
// disc→movie ownership, and the createBoxset payload.
public class ContributionBoxsetTests
{
    private static ReleaseTitle MainTitle(int index, string name, int? year = null, string? tmdb = null, string? cid = null) => new()
    {
        Index = index, DiscDbName = name, Type = "MainMovie",
        MovieYear = year, MovieTmdbId = tmdb, MovieContributionId = cid,
    };

    private static Release BoxsetRelease() => new()
    {
        MediaTitle = "Daddy's Home 2-Movie Collection",
        Year = 2018,
        MediaType = "Movie",
        IsBoxset = true,
        Upc = "032429309961",
        ReleaseSlug = "2018-bd-us",
        Discs =
        [
            new ReleaseDisc
            {
                DiscNumber = 1, ContentHash = "H1", Format = "Blu-ray",
                Titles =
                [
                    MainTitle(0, "Daddy's Home", 2015, tmdb: "257344"),
                    MainTitle(1, "Daddy's Home 2", 2017, tmdb: "419680"),
                ],
            },
            new ReleaseDisc
            {
                DiscNumber = 2, ContentHash = "H2", Format = "DVD",
                Titles = [MainTitle(0, "Daddy's Home", 2015)],
            },
            new ReleaseDisc
            {
                DiscNumber = 3, ContentHash = "H3", Format = "Blu-ray",
                Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Gag Reel", Type = "Extra", MovieName = "Daddy's Home 2" }],
            },
        ],
    };

    [Fact]
    public void Movies_CarryTmdbIdAndContributionIdFromAnyRow()
    {
        var release = BoxsetRelease();
        release.Discs[1].Titles[0].MovieContributionId = "CID1"; // stamped on the DVD's row only

        var movies = BoxsetMovies.Movies(release);

        var m1 = movies.Single(m => m.Name == "Daddy's Home");
        Assert.Equal("257344", m1.TmdbId); // from disc 1's row
        Assert.Equal("CID1", m1.ContributionId); // from disc 2's row
    }

    [Fact]
    public void OwnerOf_MainMovieDisc_ThatMovie()
    {
        var release = BoxsetRelease();
        Assert.Equal("Daddy's Home", BoxsetMovies.OwnerOf(release, release.Discs[1])!.Name);
    }

    [Fact]
    public void OwnerOf_BonusDisc_FollowsExtraAssignment()
    {
        var release = BoxsetRelease();
        Assert.Equal("Daddy's Home 2", BoxsetMovies.OwnerOf(release, release.Discs[2])!.Name);
    }

    [Fact]
    public void OwnerOf_SharedDisc_FirstMainMovie()
    {
        var release = BoxsetRelease();
        Assert.Equal("Daddy's Home", BoxsetMovies.OwnerOf(release, release.Discs[0])!.Name);
    }

    [Fact]
    public void PlanForMovie_UsesTheMoviesIdentityAndLinksTheBoxset()
    {
        var release = BoxsetRelease();
        var movie = BoxsetMovies.Movies(release).Single(m => m.Name == "Daddy's Home 2");

        var plan = ContributionPlanBuilder.BuildFromReleaseForMovie(
            release, release.Discs[0], movie, "BOXSET1", "https://thediscdb.com");

        Assert.Equal("Daddy's Home 2", plan.MediaTitle);
        Assert.Equal(2017, plan.Year);
        Assert.Equal("419680", plan.ExternalId);
        Assert.Equal("TMDB", plan.ExternalProvider);
        Assert.Equal("Movie", plan.MediaType);
        Assert.Equal("BOXSET1", plan.BoxsetId);
        // Release-level identity (UPC, slug, disc info) still comes from the release.
        Assert.Equal("032429309961", plan.Upc);
        Assert.Equal("2018-bd-us", plan.ReleaseSlug);
        Assert.Equal("H1", plan.ContentHash);
    }

    [Fact]
    public void BoxsetPlan_CarriesSetLevelIdentityOnly()
    {
        var plan = ContributionPlanBuilder.BuildBoxsetPlan(BoxsetRelease());

        Assert.Equal("Daddy's Home 2-Movie Collection", plan.Title);
        Assert.Equal("2018-bd-us", plan.Slug);
        Assert.Equal("032429309961", plan.Upc);
        Assert.Equal(2018, plan.Year);
    }
}
