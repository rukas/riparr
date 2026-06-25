using Ripper.Core.Models;

namespace Ripper.Core.Naming;

/// <summary>
/// Builds the Plex-style output filename for a title. Direct port of <c>Get-OutputFileName</c>
/// (Rip-Disc.ps1 808-883): TV episodes become <c>Show SxxExx Episode</c>, main features/episodes
/// become <c>Name (Year)</c> (optionally with an <c>{edition-X}</c> tag), other DiscDB items become
/// Plex inline extras (<c>Name-trailer/-deleted/-other</c>), and unmapped titles fall back to a
/// generic <c>Name (Year) Title NN</c> / <c>Name Title NN</c>.
/// </summary>
public static class PlexNamer
{
    // DiscDB itemType -> Plex extra suffix.
    private static readonly Dictionary<string, string> ExtraTypeMap = new()
    {
        ["Extra"] = "other",
        ["DeletedScene"] = "deleted",
        ["Trailer"] = "trailer",
    };

    public static string GetOutputFileName(ReleaseResult release, DiscDbTitle title, int titleIndex, string edition = "")
    {
        var mediaItem = release.MediaItem;
        var isTv = mediaItem?.Type is "TV" or "Series";

        if (title.HasItem && title.Item is not null)
        {
            var item = title.Item;
            var itemItemType = item.Type;

            if (isTv && item.Season.HasValue && item.Episode.HasValue)
            {
                // TV Show: ShowName S01E01 EpisodeTitle
                var season = item.Season.Value.ToString("00");
                var episode = item.Episode.Value.ToString("00");
                var showName = FileNameSanitizer.SanitizeName(mediaItem?.Title);
                var itemTitle = FileNameSanitizer.SanitizeName(item.Title);
                return $"{showName} S{season}E{episode} {itemTitle}";
            }

            if (itemItemType is "MainMovie" or "episode")
            {
                // Main movie feature or episode (item.type is "Movie" or "Episode").
                var movieName = FileNameSanitizer.SanitizeName(mediaItem?.Title);
                var year = mediaItem?.Year;
                return string.IsNullOrEmpty(edition)
                    ? $"{movieName} ({year})"
                    : $"{movieName} ({year}) {{edition-{edition}}}";
            }

            // Movie Extra: Descriptive Name-extra_type (Plex inline format).
            var extraName = FileNameSanitizer.SanitizeName(item.Title);
            var extraType = itemItemType is not null && ExtraTypeMap.TryGetValue(itemItemType, out var mapped)
                ? mapped
                : "other";
            return $"{extraName}-{extraType}";
        }

        // No specific mapping, use generic naming.
        var mediaName = FileNameSanitizer.SanitizeName(mediaItem?.Title);
        if (isTv)
        {
            return $"{mediaName} Title {titleIndex:00}";
        }
        var fallbackYear = mediaItem?.Year;
        return $"{mediaName} ({fallbackYear}) Title {titleIndex:00}";
    }
}
