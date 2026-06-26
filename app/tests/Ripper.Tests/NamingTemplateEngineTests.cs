using Ripper.Core.Naming;

namespace Ripper.Tests;

// The Sonarr/Radarr-style token engine: substitution, numeric padding, optional groups, cleanup.
public class NamingTemplateEngineTests
{
    private static string Render(string fmt, params (string, string?)[] tokens) =>
        NamingTemplateEngine.Render(fmt, tokens.ToDictionary(t => t.Item1, t => t.Item2));

    [Fact]
    public void SubstitutesTokensCaseInsensitively()
    {
        Assert.Equal("Blade Runner (1982)",
            Render("{Movie Title} ({Release Year})", ("Movie Title", "Blade Runner"), ("release year", "1982")));
    }

    [Fact]
    public void PadsNumericTokens()
    {
        Assert.Equal("S01E07", Render("S{Season:00}E{Episode:00}", ("Season", "1"), ("Episode", "7")));
    }

    [Fact]
    public void PadsSeasonZeroForSpecials()
    {
        Assert.Equal("Season 00", Render("Season {Season:00}", ("Season", "0")));
    }

    [Fact]
    public void OptionalGroupDropsWhenInnerTokenEmpty()
    {
        Assert.Equal("Show - S01E01",
            Render("{Series Title} - S{Season:00}E{Episode:00}{ - {Episode Title}}",
                ("Series Title", "Show"), ("Season", "1"), ("Episode", "1"), ("Episode Title", "")));
    }

    [Fact]
    public void OptionalGroupKeptWhenInnerTokenPresent()
    {
        Assert.Equal("Show - S01E01 - Pilot",
            Render("{Series Title} - S{Season:00}E{Episode:00}{ - {Episode Title}}",
                ("Series Title", "Show"), ("Season", "1"), ("Episode", "1"), ("Episode Title", "Pilot")));
    }

    [Fact]
    public void TrailingEmptyTokenLeavesNoDanglingSpace()
    {
        Assert.Equal("Movie (2019)",
            Render("{Movie Title} ({Release Year}) {Edition}",
                ("Movie Title", "Movie"), ("Release Year", "2019"), ("Edition", "")));
    }

    [Fact]
    public void UnknownTokensRenderEmpty()
    {
        Assert.Equal("A", Render("A{Nonexistent}"));
    }
}
