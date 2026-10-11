using Riparr.Core.Releases;

namespace Riparr.Tests;

// MediaTypeDetector.GuessFromTitle: the Movie/Series heuristic used for Amazon- and label-resolved
// releases (DiscDB matches carry the authoritative MediaItem.Type instead).
public class MediaTypeDetectorTests
{
    [Theory]
    [InlineData("Game of Thrones: Season 1", "Series")]
    [InlineData("Band of Brothers: The Complete Series [Blu-ray]", "Series")]
    [InlineData("Chernobyl Miniseries", "Series")]
    [InlineData("The Office Seasons 1-9", "Series")]
    [InlineData("GAME_OF_THRONES_S1_DISC1", "Series")]      // volume-label style (underscores)
    [InlineData("Dune Part Two", "Movie")]
    [InlineData("Se7en [Blu-ray]", "Movie")]                 // "s7" inside a word must not match
    [InlineData("Indiana Jones 4-Movie Collection", "Movie")]
    [InlineData("PROJECT_X", "Movie")]
    [InlineData(null, "Movie")]
    [InlineData("", "Movie")]
    public void GuessFromTitleDetectsSeriesMarkers(string? title, string expected) =>
        Assert.Equal(expected, MediaTypeDetector.GuessFromTitle(title));

    // "TV" and "Series" (any case) both mean a series, so naming, the library root and promote agree.
    [Theory]
    [InlineData("Series", true)]
    [InlineData("TV", true)]
    [InlineData("tv", true)]
    [InlineData("Movie", false)]
    [InlineData(null, false)]
    public void IsSeriesTypeAcceptsTvAndSeries(string? mediaType, bool expected) =>
        Assert.Equal(expected, MediaTypeDetector.IsSeriesType(mediaType));

    [Fact]
    public void ReleaseWithTvMediaTypeIsSeries() =>
        Assert.True(new Release { MediaType = "TV" }.IsSeries);
}
