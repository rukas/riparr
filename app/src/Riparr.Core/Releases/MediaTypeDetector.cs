using System.Text.RegularExpressions;

namespace Riparr.Core.Releases;

/// <summary>
/// Best-effort "Movie" vs "Series" guess for releases that didn't match DiscDB (where MediaItem.Type
/// is authoritative). Looks for TV markers in a product title or disc volume label — advisory only;
/// the user can correct the type on /contributions.
/// </summary>
public static partial class MediaTypeDetector
{
    /// <summary>Whether a media-type value means TV. DiscDB items and older rows carry either "Series" or
    /// "TV"; every series-vs-movie decision (naming, library root, promote) goes through this so they agree.</summary>
    public static bool IsSeriesType(string? mediaType) =>
        string.Equals(mediaType, "Series", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mediaType, "TV", StringComparison.OrdinalIgnoreCase);

    public static string GuessFromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "Movie";
        // Volume labels separate words with underscores ("GAME_OF_THRONES_S1_DISC1"), which defeat \b.
        var normalized = title.Replace('_', ' ');
        return SeriesHint().IsMatch(normalized) ? "Series" : "Movie";
    }

    // "Season 2", "The Complete Series", "Miniseries", label-style "S1"/"S01". Deliberately narrow —
    // a false "Movie" just means the user flips one select, while a loose match (e.g. "Collection")
    // would mis-tag movie box sets.
    [GeneratedRegex(@"\b(seasons?|mini-?series|series|episodes|s\d{1,2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesHint();
}
