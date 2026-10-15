using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Core.Naming;

/// <summary>
/// Produces Sonarr/Radarr-style, Plex/Jellyfin-ready paths from a resolved release + DiscDB title,
/// driven by the format strings in <see cref="NamingOptions"/>. Yields a media library folder
/// (<c>Movie (Year)</c> / <c>Show (Year)</c>) plus, per title, a path *relative to that folder*:
/// a bare filename for movies/extras, or <c>Season NN/Episode</c> for TV. Supersedes the old
/// fixed <c>PlexNamer</c> (the inline-extra suffixes live here now).
/// </summary>
public static class MediaNamer
{
    // DiscDB item type -> Plex inline-extra suffix. Anything unmapped falls back to "other".
    private static readonly Dictionary<string, string> ExtraTypeMap = new()
    {
        ["Extra"] = "other",
        ["DeletedScene"] = "deleted",
        ["Trailer"] = "trailer",
        ["Featurette"] = "featurette",
        ["Interview"] = "interview",
        ["Short"] = "short",
        ["Scene"] = "scene",
        // No Plex/Jellyfin extras suffix for music videos — falls through to "other".
    };

    /// <summary>The library folder for the release (e.g. <c>Blade Runner (1982)</c>), already sanitized.</summary>
    public static string GetMediaFolderName(ReleaseResult? release, string fallbackName, NamingOptions options)
    {
        // A box set has no single movie folder — its name is only a display/grouping key; each
        // title's per-movie folder rides in the title's relative path instead.
        if (release?.IsBoxset == true)
        {
            var boxsetName = release.Release?.Boxset?.Title ?? release.Release?.Title ?? fallbackName;
            return Segment(string.IsNullOrWhiteSpace(boxsetName) ? "Unknown" : boxsetName);
        }

        var media = release?.MediaItem;
        if (media is null)
            return Segment(string.IsNullOrWhiteSpace(fallbackName) ? "Unknown" : fallbackName);

        var format = IsTv(media) ? options.SeriesFolderFormat : options.MovieFolderFormat;
        return Segment(NamingTemplateEngine.Render(format, BuildContext(release!, null, "").ToTokens()));
    }

    /// <summary>The library folder for one movie of a box set (e.g. <c>Daddy's Home (2015)</c>),
    /// rendered from the same movie-folder template as a standalone release.</summary>
    public static string GetMovieFolderName(DiscDbMediaItem media, NamingOptions options)
    {
        var ctx = new NamingContext
        {
            MovieTitle = FileNameSanitizer.SanitizeName(media.Title),
            ReleaseYear = media.Year,
            SeriesTitle = FileNameSanitizer.SanitizeName(media.Title),
            SeriesYear = media.Year,
            Edition = "",
        };
        return Segment(NamingTemplateEngine.Render(options.MovieFolderFormat, ctx.ToTokens()));
    }

    /// <summary>
    /// Path for a title relative to the media folder: <c>Movie (Year)</c> for a feature,
    /// <c>Name-trailer</c> for an extra, or <c>Season 01/Show - S01E01 - Title</c> for an episode.
    /// Forward-slash separated (the worker normalises before writing).
    /// </summary>
    public static string GetTitleRelativePath(
        ReleaseResult release, DiscDbTitle title, int titleIndex, string edition, NamingOptions options,
        DiscDbMediaItem? attributedMedia = null)
    {
        var media = attributedMedia ?? release.MediaItem;
        var isTv = IsTv(media);

        if (title.HasItem && title.Item is not null)
        {
            var item = title.Item;
            var ctx = BuildContext(release, title, edition, attributedMedia);

            if (isTv && item.Season.HasValue && item.Episode.HasValue)
            {
                var seasonFolder = Segment(NamingTemplateEngine.Render(options.SeasonFolderFormat, ctx.ToTokens()));
                var episodeFile = Segment(NamingTemplateEngine.Render(options.EpisodeFileFormat, ctx.ToTokens()));
                return $"{seasonFolder}/{episodeFile}";
            }

            if (item.Type is "MainMovie" or "episode")
                return Segment(NamingTemplateEngine.Render(options.MovieFileFormat, ctx.ToTokens()));

            // Extra: "Descriptive Name-extra_type" (Plex inline format), placed in the media folder.
            var extraName = FileNameSanitizer.SanitizeName(item.Title);
            var extraType = item.Type is not null && ExtraTypeMap.TryGetValue(item.Type, out var mapped) ? mapped : "other";
            return Segment($"{extraName}-{extraType}");
        }

        // No specific item mapping: generic fallback name.
        var name = FileNameSanitizer.SanitizeName(media?.Title);
        var year = !isTv && media?.Year is int y ? $" ({y})" : "";
        return Segment($"{name}{year} Title {titleIndex:00}");
    }

    /// <summary>Sample movie + episode outputs for the Settings live preview. The movie sample
    /// carries an edition so the {Edition} token's effect is visible.</summary>
    public static string PreviewMovie(NamingOptions o)
    {
        var r = SampleMovie();
        return $"{GetMediaFolderName(r, "", o)}/{GetTitleRelativePath(r, r.Release!.Discs[0].Titles[0], 0, "The Final Cut", o)}.mkv";
    }

    public static string PreviewEpisode(NamingOptions o)
    {
        var r = SampleSeries();
        return $"{GetMediaFolderName(r, "", o)}/{GetTitleRelativePath(r, r.Release!.Discs[0].Titles[0], 0, "", o)}.mkv";
    }

    private static NamingContext BuildContext(
        ReleaseResult release, DiscDbTitle? title, string edition, DiscDbMediaItem? attributedMedia = null)
    {
        var media = attributedMedia ?? release.MediaItem;
        var item = title?.Item;
        return new NamingContext
        {
            MovieTitle = FileNameSanitizer.SanitizeName(media?.Title),
            ReleaseYear = media?.Year,
            SeriesTitle = FileNameSanitizer.SanitizeName(media?.Title),
            SeriesYear = media?.Year,
            Season = item?.Season,
            Episode = item?.Episode,
            EpisodeTitle = FileNameSanitizer.SanitizeName(item?.Title),
            Edition = edition,
        };
    }

    private static bool IsTv(DiscDbMediaItem? media) => MediaTypeDetector.IsSeriesType(media?.Type);

    // Sanitize a single path segment; illegal chars -> underscore, spaces preserved (Plex edition braces survive).
    private static string Segment(string value) => FileNameSanitizer.SanitizePathSegment(value);

    private static ReleaseResult SampleMovie() => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = "Blade Runner", Year = 1982, Type = "Movie" },
        Release = new DiscDbRelease
        {
            FullTitle = "Blade Runner (1982)",
            Discs = [new DiscDbDisc { Index = 0, Titles =
            [
                new DiscDbTitle { Index = 0, HasItem = true, ItemType = "MainMovie", Item = new DiscDbItem { Title = "Blade Runner", Type = "MainMovie" } },
            ] }],
        },
    };

    private static ReleaseResult SampleSeries() => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = "Firefly", Year = 2002, Type = "Series" },
        Release = new DiscDbRelease
        {
            FullTitle = "Firefly: The Complete Series",
            Discs = [new DiscDbDisc { Index = 0, Titles =
            [
                new DiscDbTitle { Index = 0, HasItem = true, ItemType = "episode", Item = new DiscDbItem { Title = "Serenity", Type = "episode", Season = 1, Episode = 1 } },
            ] }],
        },
    };
}
