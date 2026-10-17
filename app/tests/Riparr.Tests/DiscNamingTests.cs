using Riparr.Core.Contribution;
using Riparr.Core.Releases;

namespace Riparr.Tests;

// How TheDiscDB's catalogue names discs: a one-season TV set "Disc 2" / disc-2 (The Simpsons Season 20), a set
// spanning seasons "Season 1 Disc 2" / s01d02 (Smallville: The Complete Series), movies by format.
public class DiscNamingTests
{
    private static Release Series(params string[] labels) => new()
    {
        MediaType = "Series",
        Discs = [.. labels.Select((l, i) => new ReleaseDisc { DiscNumber = i + 1, DiscName = l, Format = "DVD" })],
    };

    [Fact]
    public void A_season_set_numbers_discs_by_their_label_not_the_rip_order()
    {
        // Smallville Season 3: disc 1 couldn't be read, so disc 2 was ripped first and is Riparr's disc 1.
        var release = Series("SMALLVILLE SEASON 3 DISC 2", "SMALLVILLE SEASON 3 DISC 3", "SMALLVILLE SEASON 3 DISC 6");

        Assert.Equal(new DiscNameSuggestion("Disc 2", "disc-2"), DiscNaming.Suggest(release, release.Discs[0]));
        Assert.Equal(new DiscNameSuggestion("Disc 6", "disc-6"), DiscNaming.Suggest(release, release.Discs[2]));
    }

    [Fact]
    public void A_set_spanning_seasons_names_season_and_disc()
    {
        var release = Series("FRIENDS_S1_D1", "FRIENDS_S1_D2", "FRIENDS_S2_D1");

        Assert.Equal(new DiscNameSuggestion("Season 1 Disc 2", "s01d02"), DiscNaming.Suggest(release, release.Discs[1]));
        Assert.Equal(new DiscNameSuggestion("Season 2 Disc 1", "s02d01"), DiscNaming.Suggest(release, release.Discs[2]));
    }

    [Fact]
    public void A_label_without_a_disc_number_falls_back_to_the_disc_number()
    {
        var release = Series("SHOW", "SHOW");
        Assert.Equal(new DiscNameSuggestion("Disc 2", "disc-2"), DiscNaming.Suggest(release, release.Discs[1]));
    }

    [Fact]
    public void Movies_keep_their_format_slugs()
    {
        var movie = new Release { MediaType = "Movie", Discs = [new ReleaseDisc { DiscNumber = 1, DiscName = "WAR_DOGS", Format = "Blu-ray" }] };
        Assert.Null(DiscNaming.Suggest(movie, movie.Discs[0]));
    }

    [Theory]
    [InlineData("disc-2", true)]
    [InlineData("s01d02", true)]
    [InlineData("season-1-disc-2", true)]
    [InlineData("dvd-2", true)]
    [InlineData("blu-ray", true)]
    [InlineData("smallville-disc", false)]
    public void TheDiscDB_TV_slugs_count_as_conventional(string slug, bool conventional) =>
        Assert.Equal(conventional, ContributionPlanBuilder.IsConventionDiscSlug(slug));

    [Fact]
    public void A_blank_TV_slug_submits_as_its_place_in_the_set()
    {
        var release = Series("SMALLVILLE SEASON 3 DISC 4");
        release.MediaTitle = "Smallville";
        var plan = ContributionPlanBuilder.BuildFromRelease(release, release.Discs[0], "https://thediscdb.com");
        Assert.Equal("disc-4", plan.DiscSlug);
    }
}
