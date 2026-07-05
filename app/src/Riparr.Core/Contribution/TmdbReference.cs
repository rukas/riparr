using System.Text.RegularExpressions;

namespace Riparr.Core.Contribution;

/// <summary>
/// Parses a user-entered TMDB reference into an id (+ media type when the form reveals it). Accepts a
/// bare numeric id (<c>68734</c>) or a themoviedb.org URL (<c>.../movie/68734-argo</c>, <c>.../tv/1399</c>).
/// Used to let the user supply the <c>externalId</c> a contribution needs when the release wasn't matched
/// to a DiscDB entry (so no TMDB id was carried automatically).
/// </summary>
public static partial class TmdbReference
{
    /// <summary>
    /// True when <paramref name="input"/> yields a TMDB id. <paramref name="mediaType"/> is "Movie"/"Series"
    /// only for the URL form (which names the kind); null for a bare id, where the caller keeps the
    /// release's existing media type.
    /// </summary>
    public static bool TryParse(string? input, out string id, out string? mediaType)
    {
        id = "";
        mediaType = null;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var s = input.Trim();

        var url = UrlPattern().Match(s);
        if (url.Success)
        {
            id = url.Groups["id"].Value;
            mediaType = url.Groups["kind"].Value.Equals("tv", StringComparison.OrdinalIgnoreCase) ? "Series" : "Movie";
            return true;
        }

        if (BarePattern().IsMatch(s))
        {
            id = s;
            return true;
        }

        return false;
    }

    [GeneratedRegex(@"themoviedb\.org/(?<kind>movie|tv)/(?<id>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex BarePattern();
}
