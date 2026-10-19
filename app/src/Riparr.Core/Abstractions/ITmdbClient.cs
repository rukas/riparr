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
    /// <summary>True when a token is configured — the UI shows the search box only then.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Search for a movie/show by <paramref name="query"/>. <paramref name="mediaType"/> narrows the
    /// endpoint: <c>"Movie"</c> → <c>/search/movie</c>, <c>"Series"</c> → <c>/search/tv</c>; null uses
    /// <c>/search/multi</c> (both, with <c>person</c> hits dropped). Hits come back most-relevant first.
    /// </summary>
    Task<TmdbSearchResult> SearchAsync(string query, string? mediaType = null, CancellationToken ct = default);

    /// <summary>A TV season's episodes (number, name, runtime, overview) — evidence for ordering a TV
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
