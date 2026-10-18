using Riparr.Core.Contribution;
using Riparr.Core.Releases;

namespace Riparr.Tests;

public class ContributionRequirementsTests
{
    private static readonly ContributionDefaults Us = new("en-us", "1");

    [Fact]
    public void A_bare_unidentified_release_lists_everything_TheDiscDB_requires()
    {
        var release = new Release { MediaTitle = "DENNIS THE MENACE STRIKES AGAIN" };

        var missing = ContributionRequirements.Missing(release, Us);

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

        Assert.Empty(ContributionRequirements.Missing(release, Us));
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

        Assert.Equal(["a year and TMDB id for every movie in the set"], ContributionRequirements.Missing(release, Us));

        release.Movies[1].TmdbId = "419680";
        Assert.Empty(ContributionRequirements.Missing(release, Us));
    }

    [Fact]
    public void Without_a_default_the_locale_and_region_are_required()
    {
        var release = new Release
        {
            MediaTitle = "Heat", Year = 1995, TmdbId = "949", Upc = "024543617631",
            ReleaseDate = "2017-05-16", CoverUrl = "https://example.com/front.jpg",
        };

        Assert.Equal(["Locale", "Region code"], ContributionRequirements.Missing(release, ContributionDefaults.None));

        release.Locale = "en-GB";
        release.RegionCode = "b";
        Assert.Empty(ContributionRequirements.Missing(release, ContributionDefaults.None)); // normalized: en-gb, B
    }

    [Theory]
    [InlineData("english", "1", "Locale")]       // not language-country
    [InlineData("de", "2", "Locale")]            // a language doesn't say which market
    [InlineData("en-us", "Regin free", "Region code")]
    [InlineData("en-us", "A,1", "Region code")]  // Blu-ray and DVD regions mixed up in one set
    public void Malformed_values_block_the_submit(string locale, string region, string blocked)
    {
        var release = new Release
        {
            MediaTitle = "Heat", Year = 1995, TmdbId = "949", Upc = "024543617631",
            ReleaseDate = "2017-05-16", CoverUrl = "https://example.com/front.jpg", Locale = locale, RegionCode = region,
        };

        Assert.Equal([blocked], ContributionRequirements.Missing(release, Us));
    }

    [Fact]
    public void A_malformed_setting_is_no_default_at_all()
    {
        var defaults = ContributionDefaults.From(new Riparr.Core.Configuration.ContributionOptions
        {
            DefaultLocale = "English", DefaultRegionCode = "Regin free",
        });
        Assert.Equal((null, null), (defaults.Locale, defaults.RegionCode));
    }

    [Theory]
    [InlineData("ABC", "A,B,C")]
    [InlineData("A + B", "A,B")]
    [InlineData("region free", "Region free")]
    [InlineData("0", "Region free")]
    [InlineData("2,1", "1,2")]
    [InlineData("A,B,C; 1", "A,B,C; 1")]
    [InlineData("Regin free", "Regin free")] // left alone, and invalid
    public void Region_codes_are_spelled_one_way(string input, string expected) =>
        Assert.Equal(expected, ReleaseRegionChoices.NormalizeRegionCode(input));

    [Theory]
    [InlineData("en_US", "en-us")]
    [InlineData("en-uk", "en-gb")]
    [InlineData(" DE-de ", "de-de")]
    public void Locales_are_spelled_one_way(string input, string expected) =>
        Assert.Equal(expected, ReleaseRegionChoices.NormalizeLocale(input));
}
