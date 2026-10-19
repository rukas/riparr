using Riparr.Core.Library;
using Riparr.Core.Releases;

namespace Riparr.Tests;

// The pure pieces of the library search: reading the search box, the format scale, title folding, the verdict,
// and cover addresses.
public class LibraryLogicTests
{
    [Theory]
    [InlineData("012569828708", LibraryQueryKind.Upc, "012569828708")]
    [InlineData("0 12569 82870 8", LibraryQueryKind.Upc, "012569828708")]
    [InlineData("5051892002271", LibraryQueryKind.Upc, "5051892002271")]
    [InlineData("12345670", LibraryQueryKind.Upc, "12345670")]
    [InlineData("b00005jndo", LibraryQueryKind.Asin, "B00005JNDO")]
    [InlineData("Heat", LibraryQueryKind.Title, "Heat")]
    [InlineData("12345", LibraryQueryKind.Title, "12345")]
    public void Classifies_the_search_box(string input, LibraryQueryKind kind, string text)
    {
        var query = LibraryQuery.Parse(input)!;
        Assert.Equal(kind, query.Kind);
        Assert.Equal(text, query.Text);
        Assert.Null(query.Year);
    }

    [Theory]
    [InlineData("Heat 1995", "Heat", 1995)]
    [InlineData("Heat (1995)", "Heat", 1995)]
    [InlineData("Blade Runner 2049", "Blade Runner", 2049)] // the search retries as a whole title when this finds nothing
    public void Splits_a_trailing_year_off_a_title(string input, string title, int year)
    {
        var query = LibraryQuery.Parse(input)!;
        Assert.Equal(LibraryQueryKind.Title, query.Kind);
        Assert.Equal(title, query.Text);
        Assert.Equal(year, query.Year);
    }

    [Fact]
    public void A_title_that_is_only_a_year_stays_a_title()
    {
        var query = LibraryQuery.Parse("2012")!;
        Assert.Equal("2012", query.Text);
        Assert.Null(query.Year);
    }

    [Fact]
    public void Blank_input_is_no_query() => Assert.Null(LibraryQuery.Parse("   "));

    [Theory]
    [InlineData("4K UHD", MediaFormats.Uhd)]
    [InlineData("4K", MediaFormats.Uhd)]
    [InlineData("Blu-ray", MediaFormats.Hd)]
    [InlineData("DVD", MediaFormats.Sd)]
    [InlineData("", MediaFormats.Unknown)]
    [InlineData("VHS", MediaFormats.Unknown)]
    public void Ranks_disc_formats(string format, int rank) => Assert.Equal(rank, MediaFormats.RankOfDisc(format));

    [Theory]
    [InlineData("4k", MediaFormats.Uhd, "4K")]
    [InlineData("1080", MediaFormats.Hd, "1080p")]
    [InlineData("720", MediaFormats.Hd, "720p")]
    [InlineData("576", MediaFormats.Sd, "SD")]
    [InlineData("480", MediaFormats.Sd, "SD")]
    [InlineData("sd", MediaFormats.Sd, "SD")]
    public void Ranks_and_labels_plex_resolutions(string resolution, int rank, string label)
    {
        Assert.Equal(rank, MediaFormats.RankOfResolution(resolution));
        Assert.Equal(label, MediaFormats.ResolutionLabel(resolution));
    }

    [Fact]
    public void Resolution_labels_are_distinct_and_best_first() =>
        Assert.Equal(["4K", "1080p", "SD"],
            MediaFormats.ResolutionLabels([new("480"), new("1080"), new("4k"), new("1080"), new("sd")]));

    [Theory]
    [InlineData("The Matrix", "matrix")]
    [InlineData("Amélie", "amelie")]
    [InlineData("Ocean's Eleven", "oceans eleven")]
    [InlineData("Fast & Furious", "fast and furious")]
    [InlineData("Star Wars: Episode IV – A New Hope", "star wars episode iv a new hope")]
    [InlineData("A", "a")]
    public void Folds_titles(string title, string key) => Assert.Equal(key, TitleKey.Normalize(title));

    [Theory]
    [InlineData("the matrix", "The Matrix", 3)]
    [InlineData("matrix", "The Matrix Reloaded", 2)]
    [InlineData("reloaded", "The Matrix Reloaded", 1)]
    [InlineData("matr", "The Matrix", 2)]
    [InlineData("atrix", "The Matrix", 0)]
    [InlineData("heat", "Wheat", 0)]
    public void Scores_title_matches(string query, string candidate, int score) =>
        Assert.Equal(score, TitleKey.MatchScore(TitleKey.Normalize(query), TitleKey.Normalize(candidate)));

    [Theory]
    [InlineData(false, 0, 3, LibraryVerdict.DontHave)]
    [InlineData(true, MediaFormats.Hd, MediaFormats.Uhd, LibraryVerdict.Upgrade)]
    [InlineData(true, MediaFormats.Uhd, MediaFormats.Hd, LibraryVerdict.HaveIt)]
    [InlineData(true, MediaFormats.Hd, MediaFormats.Hd, LibraryVerdict.HaveIt)]
    [InlineData(true, MediaFormats.Hd, MediaFormats.Unknown, LibraryVerdict.HaveIt)] // a title search: nothing to compare
    [InlineData(true, MediaFormats.Unknown, MediaFormats.Uhd, LibraryVerdict.HaveIt)] // owned, format unknown: don't guess
    public void Decides_the_verdict(bool owned, int ownedRank, int productRank, LibraryVerdict verdict) =>
        Assert.Equal(verdict, LibraryVerdicts.Decide(owned, ownedRank, productRank));

    [Fact]
    public void Local_cover_addresses_round_trip()
    {
        var id = Guid.NewGuid();
        var url = CoverUrls.Local(id, CoverSide.Back, DateTimeOffset.UnixEpoch.AddSeconds(5));
        Assert.Equal($"covers/{id}/back.jpg?v=5000", url);
        Assert.True(CoverUrls.TryParseLocal(url, out var parsed, out var side));
        Assert.Equal(id, parsed);
        Assert.Equal(CoverSide.Back, side);
        Assert.True(CoverUrls.IsLocal("/" + url));
        Assert.False(CoverUrls.IsLocal("https://thediscdb.com/images/x.jpg"));
        Assert.False(CoverUrls.IsLocal($"covers/{id}/side.jpg"));
    }

    [Fact]
    public void The_status_api_leaves_out_inline_images()
    {
        Assert.Null(CoverUrls.ForApi("data:image/png;base64,AAAA"));
        Assert.Equal("covers/x/front.jpg", CoverUrls.ForApi("covers/x/front.jpg"));
        Assert.Equal("https://a/b.jpg", CoverUrls.ForApi("https://a/b.jpg"));
    }
}
