using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Naming;

namespace Riparr.Tests;

// MediaNamer: library folder + per-title relative path for movies, episodes, specials, extras.
public class MediaNamerTests
{
    private static readonly NamingOptions Defaults = new();

    private static ReleaseResult Movie(string title = "Blade Runner", int year = 1982) => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = title, Year = year, Type = "Movie" },
        Release = new DiscDbRelease { FullTitle = $"{title} ({year})", Discs = [] },
    };

    private static ReleaseResult Series(string title = "Firefly", int year = 2002) => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = title, Year = year, Type = "Series" },
        Release = new DiscDbRelease { FullTitle = title, Discs = [] },
    };

    private static DiscDbTitle MainMovie(string title = "Blade Runner") =>
        new() { Index = 0, HasItem = true, ItemType = "MainMovie", Item = new DiscDbItem { Title = title, Type = "MainMovie" } };

    private static DiscDbTitle Episode(int season, int episode, string title) =>
        new() { Index = 0, HasItem = true, ItemType = "episode", Item = new DiscDbItem { Title = title, Type = "episode", Season = season, Episode = episode } };

    [Fact]
    public void MovieFolderAndFile()
    {
        var r = Movie();
        Assert.Equal("Blade Runner (1982)", MediaNamer.GetMediaFolderName(r, "", Defaults));
        Assert.Equal("Blade Runner (1982)", MediaNamer.GetTitleRelativePath(r, MainMovie(), 0, "", Defaults));
    }

    [Fact]
    public void MovieFolderDropsEmptyYearParens()
    {
        // Unmatched disc where the year is unknown (Amazon found the title only): the folder is just the
        // title, not "The Greatest Showman ()".
        var r = new ReleaseResult
        {
            Source = ReleaseSource.Amazon,
            MediaItem = new DiscDbMediaItem { Title = "The Greatest Showman", Year = null, Type = "Movie" },
        };
        Assert.Equal("The Greatest Showman", MediaNamer.GetMediaFolderName(r, "", Defaults));
    }

    [Fact]
    public void MovieWithEditionTagged()
    {
        var r = Movie();
        Assert.Equal("Blade Runner (1982) {edition-4K}",
            MediaNamer.GetTitleRelativePath(r, MainMovie(), 0, "4K", Defaults));
    }

    [Fact]
    public void SeriesFolderAndEpisodeInSeasonSubfolder()
    {
        var r = Series();
        Assert.Equal("Firefly (2002)", MediaNamer.GetMediaFolderName(r, "", Defaults));
        Assert.Equal("Season 01/Firefly - S01E02 - Out of Gas",
            MediaNamer.GetTitleRelativePath(r, Episode(1, 2, "Out of Gas"), 0, "", Defaults));
    }

    [Fact]
    public void SpecialsGoInSeasonZero()
    {
        var r = Series();
        Assert.StartsWith("Season 00/",
            MediaNamer.GetTitleRelativePath(r, Episode(0, 1, "Pilot Promo"), 0, "", Defaults));
    }

    [Fact]
    public void ExtraUsesInlinePlexSuffix()
    {
        var r = Movie();
        var trailer = new DiscDbTitle { Index = 1, HasItem = true, ItemType = "Trailer", Item = new DiscDbItem { Title = "Teaser", Type = "Trailer" } };
        Assert.Equal("Teaser-trailer", MediaNamer.GetTitleRelativePath(r, trailer, 1, "", Defaults));
    }

    [Theory]
    [InlineData("Extra", "other")]
    [InlineData("DeletedScene", "deleted")]
    [InlineData("Trailer", "trailer")]
    [InlineData("Featurette", "featurette")]
    [InlineData("Interview", "interview")]
    [InlineData("Short", "short")]
    [InlineData("Scene", "scene")]
    [InlineData("Music", "other")] // no Plex music-video suffix - falls back to "other"
    [InlineData("SomethingUnknown", "other")] // unmapped types fall back to "other"
    public void ExtraTypeMapsToPlexSuffix(string itemType, string expectedSuffix)
    {
        var r = Movie();
        var extra = new DiscDbTitle { Index = 1, HasItem = true, ItemType = itemType, Item = new DiscDbItem { Title = "Bonus", Type = itemType } };
        Assert.Equal($"Bonus-{expectedSuffix}", MediaNamer.GetTitleRelativePath(r, extra, 1, "", Defaults));
    }

    [Fact]
    public void NoReleaseFallsBackToDiscName()
    {
        Assert.Equal("MY DISC", MediaNamer.GetMediaFolderName(null, "MY DISC", Defaults));
    }

    [Fact]
    public void IllegalCharactersSanitizedFromFolder()
    {
        var r = Movie("Sci-Fi: A/B*Test?", 2021);
        Assert.DoesNotContain(MediaNamer.GetMediaFolderName(r, "", Defaults), c => "\\/:*?\"<>|".Contains(c));
    }
}
