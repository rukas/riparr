using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Tests;

public class ReleaseSeasonTests
{
    // The Pokémon Advanced Challenge DVD as it was entered: the season is in the release title, the slug
    // and the disc label, but not in the disc name or on the titles.
    private static Release Pokemon(string? releaseTitle = "Season 7: Advanced Challenge DVD",
        string? slug = "2017-season-7-advanced-challenge-dvd", string discName = "Disc 1",
        string label = "Pokemon S7 Adv Challange D1", int? titleSeason = null) => new()
    {
        MediaTitle = "Pokémon",
        MediaType = "Series",
        ReleaseTitle = releaseTitle,
        ReleaseSlug = slug,
        Discs =
        [
            new ReleaseDisc
            {
                DiscName = discName,
                DiscInfo = new DiscInfo { Name = label },
                Titles = [new ReleaseTitle { Index = 0, Season = titleSeason }],
            },
        ],
    };

    [Fact]
    public void The_slug_names_the_season()
    {
        Assert.Equal(new SeasonGuess(7, "the release slug"), ReleaseSeason.Find(Pokemon()));
    }

    [Fact]
    public void The_release_title_names_the_season_without_a_slug()
    {
        Assert.Equal(new SeasonGuess(7, "the release title"), ReleaseSeason.Find(Pokemon(slug: null)));
    }

    [Fact]
    public void The_disc_label_names_the_season_when_nothing_else_does()
    {
        Assert.Equal(new SeasonGuess(7, "the disc label"), ReleaseSeason.Find(Pokemon(releaseTitle: "DVD", slug: "2017-dvd")));
    }

    [Fact]
    public void A_season_set_on_the_titles_wins()
    {
        Assert.Equal(new SeasonGuess(6, "the titles"), ReleaseSeason.Find(Pokemon(titleSeason: 6)));
    }

    [Fact]
    public void Nothing_naming_a_season_is_no_season_not_season_one()
    {
        Assert.Null(ReleaseSeason.Find(Pokemon(releaseTitle: "DVD", slug: "2017-dvd", label: "POKEMON_ADV_D1")));
    }

    [Theory]
    [InlineData("Season 2", 2)]
    [InlineData("season-7-advanced-challenge", 7)]
    [InlineData("Series 3 Disc 1", 3)]
    [InlineData("S07", 7)]
    [InlineData("S07E01", 7)]
    [InlineData("POKEMON_S7_D1", 7)]
    [InlineData("SMALLVILLE.S01.D2", 1)]
    [InlineData("Season_04", 4)]
    [InlineData("2017-dvd", null)]
    [InlineData("Disc 1", null)]
    [InlineData("Pokemon's 2 movie", null)]
    [InlineData("SEASONS 1-3", null)]
    [InlineData("S0", null)]
    [InlineData("", null)]
    public void Season_in_text(string text, int? expected) => Assert.Equal(expected, ReleaseSeason.InText(text));
}
