using Riparr.Core.Matching;
using Riparr.Core.Models;
using Riparr.Core.Naming;

namespace Riparr.Tests;

// EditionExtractor + the multi-cut edition mapping in TitleMapper: the community convention's
// "Movie Title (Cut)" parenthetical becomes the Plex {edition-X} filename tag; the movie title in
// library filenames stays clean.
public class EditionExtractorTests
{
    [Theory]
    [InlineData("This Is 40", "This Is 40 (Unrated)", "Unrated")]
    [InlineData("Kingdom of Heaven", "Kingdom of Heaven (Director's Cut)", "Director's Cut")]
    [InlineData("Kingdom of Heaven", "Kingdom of Heaven (Director's Cut Roadshow Version)", "Director's Cut Roadshow Version")]
    // DiscDB names drop punctuation the media title has - the loose compare still matches.
    [InlineData("Batman v Superman: Dawn of Justice", "Batman v Superman Dawn of Justice (Extended Edition)", "Extended Edition")]
    [InlineData("The Lord of the Rings: The Fellowship of the Ring", "The Lord of the Rings The Fellowship of the Ring (Theatrical)", "Theatrical")]
    [InlineData("This Is 40", "This Is 40", null)]                     // bare cut: no edition invented
    [InlineData("This Is 40", "Some Other Movie (Unrated)", null)]     // prefix isn't the movie title
    [InlineData("Airplane!", "Airplane!", null)]
    [InlineData("This Is 40", null, null)]
    [InlineData(null, "(Unrated)", null)]                              // empty prefix never matches
    public void FromTitleNameExtractsTheConventionParenthetical(string? mediaTitle, string? titleName, string? expected) =>
        Assert.Equal(expected, EditionExtractor.FromTitleName(mediaTitle, titleName));

    // Editions render inside a Plex {edition-X} tag: spaces survive (Plex shows the text verbatim),
    // braces and path-illegal chars don't.
    [Theory]
    [InlineData("Extended Edition", "Extended Edition")]
    [InlineData("Director's Cut", "Director's Cut")]
    [InlineData("Cut: Final", "Cut_ Final")]
    [InlineData("{Unrated}", "_Unrated_")]
    public void SanitizeEditionKeepsSpacesStripsBraces(string input, string expected) =>
        Assert.Equal(expected, FileNameSanitizer.SanitizeEdition(input));

    // ---- End-to-end: a matched disc carrying two cuts maps to distinct, edition-tagged files ----

    private static ReleaseResult TwoCutRelease() => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = "This Is 40", Year = 2012, Type = "Movie" },
        Release = new DiscDbRelease
        {
            FullTitle = "This Is 40 (2012)",
            Asin = "T",
            Discs =
            [
                new DiscDbDisc { Index = 0, Format = "Blu-ray", Titles =
                [
                    new DiscDbTitle { Index = 0, HasItem = true, ItemType = "MainMovie", SourceFile = "00800.mpls", Duration = "2:14:00", Id = 1, Item = new DiscDbItem { Title = "This Is 40", Type = "MainMovie" } },
                    new DiscDbTitle { Index = 1, HasItem = true, ItemType = "MainMovie", SourceFile = "00801.mpls", Duration = "2:17:00", Id = 2, Item = new DiscDbItem { Title = "This Is 40 (Unrated)", Type = "MainMovie" } },
                ] },
            ],
        },
    };

    private static DiscInfo TwoCutDisc() => new()
    {
        ContentHash = "nohash",
        Titles =
        [
            new LocalTitle { Index = 0, SourceFile = "00800.mpls", Duration = "2:14:00", Size = 30 },
            new LocalTitle { Index = 1, SourceFile = "00801.mpls", Duration = "2:17:00", Size = 31 },
        ],
    };

    [Fact]
    public void MultiCutDiscTagsCutsAsEditionsWithCleanTitle()
    {
        var result = TitleMapper.GetDiscTitleMapping(TwoCutDisc(), TwoCutRelease(), discIndex: 0);

        var theatrical = result.Titles.Single(t => t.SourceFile == "00800.mpls");
        var unrated = result.Titles.Single(t => t.SourceFile == "00801.mpls");
        // Bare-titled cut stays untagged (Plex's default edition); the named cut gets the tag.
        // Filenames no longer collide (the old behavior produced "This Is 40 (2012)" twice).
        Assert.Equal("This Is 40 (2012)", theatrical.FileName);
        Assert.Equal("This Is 40 (2012) {edition-Unrated}", unrated.FileName);
    }

    [Fact]
    public void SingleCutDiscStaysUntagged()
    {
        var release = TwoCutRelease();
        release.Release!.Discs[0].Titles.RemoveAt(1); // only the bare main feature remains

        var result = TitleMapper.GetDiscTitleMapping(TwoCutDisc(), release, discIndex: 0);

        Assert.Equal("This Is 40 (2012)", result.Titles.Single(t => t.SourceFile == "00800.mpls").FileName);
    }
}
