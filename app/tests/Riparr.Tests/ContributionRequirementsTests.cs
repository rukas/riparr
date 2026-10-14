using Riparr.Core.Contribution;
using Riparr.Core.Releases;

namespace Riparr.Tests;

public class ContributionRequirementsTests
{
    [Fact]
    public void A_bare_unidentified_release_lists_everything_TheDiscDB_requires()
    {
        var release = new Release { MediaTitle = "DENNIS THE MENACE STRIKES AGAIN" };

        var missing = ContributionRequirements.Missing(release);

        Assert.Equal(["Year", "TMDB id", "UPC", "Release date", "Cover image"], missing);
        Assert.Equal("Year, TMDB id, UPC, Release date and Cover image", ContributionRequirements.Describe(missing));
    }

    [Fact]
    public void A_complete_release_is_ready()
    {
        var release = new Release
        {
            MediaTitle = "Dennis the Menace Strikes Again", Year = 1998, TmdbId = "16417", Upc = "085391200246",
            ReleaseDate = "1998-07-14", CoverUrl = "https://example.com/front.jpg",
        };

        Assert.Empty(ContributionRequirements.Missing(release));
    }

    [Fact]
    public void A_box_set_needs_each_movie_identified_rather_than_the_set()
    {
        var release = new Release
        {
            MediaTitle = "Daddy's Home 2-Movie Collection", IsBoxset = true, Upc = "032429200563",
            ReleaseDate = "2018-02-20", CoverUrl = "front.jpg",
            Movies = [new BoxsetMovie { Name = "Daddy's Home", Year = 2015, TmdbId = "274167" }, new BoxsetMovie { Name = "Daddy's Home 2", Year = 2017 }],
        };

        Assert.Equal(["a year and TMDB id for every movie in the set"], ContributionRequirements.Missing(release));

        release.Movies[1].TmdbId = "419680";
        Assert.Empty(ContributionRequirements.Missing(release));
    }
}
