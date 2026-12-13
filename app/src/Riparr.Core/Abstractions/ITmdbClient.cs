namespace Riparr.Core.Abstractions;

/// <summary>
/// Searches TheMovieDB by title so the user can pick a TMDB id by name instead of pasting it. Calls
/// TMDB's own REST API directly (TheDiscDB's <c>externalData</c> proxy only resolves an id you already
/// have), authenticating with the configured v4 read token. When no token is configured every call
/// returns <see cref="TmdbSearchResult.Ok"/> = false with an explanatory message, so the UI can simply
/// hide the search box and fall back to manual id entry.
/// </summary>
public interface ITmdbClient
{
    /// <summary>True when a token is configured - the UI shows the search box only then.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Search for a movie/show by <paramref name="query"/>. <paramref name="mediaType"/> narrows the
    /// endpoint: <c>"Movie"</c> → <c>/search/movie</c>, <c>"Series"</c> → <c>/search/tv</c>; null uses
    /// <c>/search/multi</c> (both, with <c>person</c> hits dropped). Hits come back most-relevant first.
    /// </summary>
    Task<TmdbSearchResult> SearchAsync(string query, string? mediaType = null, CancellationToken ct = default);

    /// <summary>A TV season's episodes (number, name, runtime, overview) - evidence for ordering a TV
    /// disc's titles. Null when unavailable (no token, unknown show/season, network failure).</summary>
    Task<TmdbSeason?> GetSeasonAsync(string tvId, int season, CancellationToken ct = default) =>
        Task.FromResult<TmdbSeason?>(null);

    /// <summary>The season numbers TMDB lists for a show (specials included as 0), or null when unavailable.</summary>
    Task<IReadOnlyList<int>?> GetSeasonNumbersAsync(string tvId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<int>?>(null);

    /// <summary>The movie (<paramref name="mediaType"/> <c>"Movie"</c>) or show (<c>"Series"</c>) with this id:
    /// one hit when it exists, none when TMDB has no such id; not <see cref="TmdbSearchResult.Ok"/> when it
    /// couldn't be asked (no token, network failure).</summary>
    Task<TmdbSearchResult> GetAsync(string id, string mediaType, CancellationToken ct = default) =>
        Task.FromResult(TmdbSearchResult.Fail("TMDB lookup by id isn't available."));

    /// <summary>The physical (disc) releases TMDB lists for a movie, by country; empty when it lists none, null
    /// when it couldn't be asked (no token, bad id, network failure). Movies only: TMDB keeps no release dates
    /// for shows.</summary>
    Task<IReadOnlyList<TmdbPhysicalRelease>?> GetPhysicalReleasesAsync(string movieId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TmdbPhysicalRelease>?>(null);
}

/// <summary>One TV season from TMDB.</summary>
public sealed record TmdbSeason(int Number, IReadOnlyList<TmdbEpisode> Episodes);

/// <summary>One episode of a <see cref="TmdbSeason"/>.</summary>
public sealed record TmdbEpisode(int Number, string Name, int? RuntimeMinutes, string? Overview);

/// <summary>Outcome of a TMDB search. <see cref="Hits"/> is empty (never null) on both success and failure.</summary>
public sealed record TmdbSearchResult(bool Ok, string? Error, IReadOnlyList<TmdbHit> Hits)
{
    public static TmdbSearchResult Fail(string error) => new(false, error, []);
    public static TmdbSearchResult Success(IReadOnlyList<TmdbHit> hits) => new(true, null, hits);
}

/// <summary>
/// One TMDB search result. <see cref="MediaType"/> is normalized to <c>"Movie"</c>/<c>"Series"</c> to
/// match <c>Release.MediaType</c>, so a selection can carry the kind through the same commit path as a
/// themoviedb.org URL. <see cref="PosterUrl"/> is a fully-built thumbnail URL (or null when the hit has
/// no poster).
/// </summary>
public sealed record TmdbHit(string Id, string Title, int? Year, string MediaType, string? PosterUrl);

/// <summary>One physical (disc) release TMDB lists for a movie: type 5 in <c>/movie/{id}/release_dates</c>.
/// <see cref="Country"/> is the ISO 3166-1 code; <see cref="Note"/> is TMDB's free-text note, often the format
/// or edition ("Blu-ray", "Holiday Edition"), or null.</summary>
public sealed record TmdbPhysicalRelease(string Country, DateOnly Date, string? Note);

/// <summary>Picks the date to suggest for a release from TMDB's physical releases.</summary>
public static class TmdbPhysicalReleases
{
    /// <summary>
    /// The earliest physical release in the country of <paramref name="locale"/> (its region part, e.g. the
    /// <c>US</c> of <c>en-us</c>), else the earliest in the US, else the earliest anywhere. TMDB has one entry
    /// per country and edition at best, so this is the first disc release there, not necessarily this edition's.
    /// </summary>
    public static TmdbPhysicalRelease? Pick(IReadOnlyList<TmdbPhysicalRelease> releases, string? locale)
    {
        if (releases.Count == 0) return null;
        var country = Country(locale);
        return Earliest(releases, country) ?? Earliest(releases, "US") ?? releases.MinBy(r => r.Date);
    }

    private static TmdbPhysicalRelease? Earliest(IReadOnlyList<TmdbPhysicalRelease> releases, string? country) =>
        country is null ? null : releases.Where(r => r.Country.Equals(country, StringComparison.OrdinalIgnoreCase)).MinBy(r => r.Date);

    private static string? Country(string? locale)
    {
        var dash = locale?.LastIndexOfAny(['-', '_']) ?? -1;
        var region = dash >= 0 ? locale![(dash + 1)..].Trim() : "";
        return region.Length == 2 ? region.ToUpperInvariant() : null;
    }
}
