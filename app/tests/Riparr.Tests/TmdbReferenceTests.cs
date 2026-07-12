using Riparr.Core.Contribution;

namespace Riparr.Tests;

public class TmdbReferenceTests
{
    [Theory]
    [InlineData("68734", "68734", null)]
    [InlineData("  68734  ", "68734", null)]
    [InlineData("https://www.themoviedb.org/movie/68734-argo", "68734", "Movie")]
    [InlineData("https://www.themoviedb.org/tv/1399-game-of-thrones", "1399", "Series")]
    [InlineData("themoviedb.org/movie/603", "603", "Movie")]
    public void ParsesIdAndKind(string input, string expectedId, string? expectedKind)
    {
        Assert.True(TmdbReference.TryParse(input, out var id, out var kind));
        Assert.Equal(expectedId, id);
        Assert.Equal(expectedKind, kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("tt1234567")]              // an IMDB id, not TMDB
    [InlineData("https://example.com/68734")]
    [InlineData("Argo")]
    public void RejectsNonTmdbInput(string? input)
    {
        Assert.False(TmdbReference.TryParse(input, out var id, out var kind));
        Assert.Equal("", id);
        Assert.Null(kind);
    }
}
