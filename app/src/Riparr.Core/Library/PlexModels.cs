namespace Riparr.Core.Library;

/// <summary>Whether a Plex item is a movie or a TV show.</summary>
public enum PlexItemKind
{
    Movie,
    Show,
}

/// <summary>One version of a Plex movie (a file Plex holds for it): its resolution as Plex reports it
/// (<c>4k</c>, <c>1080</c>, <c>720</c>, <c>480</c>, <c>sd</c>, …).</summary>
public sealed record PlexVersion(string Resolution);

/// <summary>
/// One movie or show in a Plex library, as the library index keeps it: the ids Plex matched it to (from its
/// <c>Guid</c> list), and for movies every version's resolution. Shows carry season/episode counts only; the
/// per-season detail is fetched on demand (<see cref="PlexShowDetail"/>).
/// </summary>
public sealed record PlexItem(
    string RatingKey,
    PlexItemKind Kind,
    string Title,
    int? Year,
    string? TmdbId,
    string? ImdbId,
    string? TvdbId,
    string? Edition,
    IReadOnlyList<PlexVersion> Versions,
    int? SeasonCount,
    int? EpisodeCount,
    string Library);

/// <summary>A season of a show in Plex and how many of its episodes Plex has.</summary>
public sealed record PlexSeason(int Number, int EpisodeCount);

/// <summary>A show's seasons and the resolutions of its episodes, read from its episode list.</summary>
public sealed record PlexShowDetail(IReadOnlyList<PlexSeason> Seasons, IReadOnlyList<PlexVersion> Versions);

/// <summary>The outcome of a Plex call: a value, or a message saying what went wrong.</summary>
public sealed record PlexResult<T>(T? Value, string? Error)
{
    public bool Ok => Error is null;

    public static PlexResult<T> Success(T value) => new(value, null);
    public static PlexResult<T> Fail(string error) => new(default, error);
}

/// <summary>A thumbnail fetched from Plex.</summary>
public sealed record PlexImage(byte[] Bytes, string ContentType);
