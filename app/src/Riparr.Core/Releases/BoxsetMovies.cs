using System.Text.RegularExpressions;

namespace Riparr.Core.Releases;

/// <summary>One movie of a box set - the single source of truth for its name, year, TMDB id, and (once
/// submitted) its TheDiscDB contribution id. Stored on <see cref="Release.Movies"/> and edited in the
/// "Movies in this set" panel; titles reference it by <see cref="Id"/> via <see cref="ReleaseTitle.MovieId"/>.
/// Mutable (the UI binds to it) and given a stable id so a rename never breaks title assignments.</summary>
public sealed class BoxsetMovie
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public int? Year { get; set; }

    /// <summary>The movie's TMDB id - each movie of a set is its own TheDiscDB contribution, which needs
    /// its own external id.</summary>
    public string? TmdbId { get; set; }

    /// <summary>The TheDiscDB contribution (encoded) id created for this movie by the automated boxset
    /// submit - resume state so a retry attaches to the same contribution.</summary>
    public string? ContributionId { get; set; }
}

/// <summary>
/// Reads the movies of a box-set release. The forward model is the explicit <see cref="Release.Movies"/>
/// list; <see cref="MigrateLegacy"/> back-fills it (and per-title <see cref="ReleaseTitle.MovieId"/>) from
/// the old per-title fields for releases that predate it. <see cref="Movies"/> falls back to deriving the
/// list on the fly when nothing is stored yet (e.g. the moment before the box is first saved).
/// </summary>
public static partial class BoxsetMovies
{
    /// <summary>The set's movies: the stored list when present, else derived from the MainMovie titles.</summary>
    public static IReadOnlyList<BoxsetMovie> Movies(Release release) =>
        release.Movies.Count > 0 ? release.Movies : Derive(release);

    /// <summary>
    /// Derive the distinct movies from a release's included MainMovie titles: the movie's identity is the
    /// title name with any trailing cut parenthetical stripped (per the convention "Movie Title (Cut)"),
    /// so several cuts of the same movie collapse into one; year/TMDB id/contribution id come from whichever
    /// of the movie's rows carry them. Used as the fallback for <see cref="Movies"/> and as the seed for
    /// <see cref="MigrateLegacy"/> and the panel's initial population - each entry gets a fresh id.
    /// </summary>
    public static List<BoxsetMovie> Derive(Release release) =>
        [.. release.Discs
            .SelectMany(d => d.Titles)
            .Where(t => t.Included && t.Type == "MainMovie" && !string.IsNullOrWhiteSpace(t.DiscDbName))
            .GroupBy(t => BaseName(t.DiscDbName!), StringComparer.OrdinalIgnoreCase)
            .Select(g => new BoxsetMovie
            {
                Name = g.Key,
                Year = g.Select(t => t.MovieYear).FirstOrDefault(y => y is not null),
                TmdbId = g.Select(t => t.MovieTmdbId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)),
                ContributionId = g.Select(t => t.MovieContributionId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)),
            })];

    /// <summary>
    /// One-time upgrade of a legacy box set (no stored <see cref="Release.Movies"/>) to the explicit model:
    /// derive the movie list, then point every title at its movie via <see cref="ReleaseTitle.MovieId"/>
    /// (MainMovies by base name, extras by their <see cref="ReleaseTitle.MovieName"/> assignment). No-op
    /// unless the release is a box set that has MainMovie titles but no stored movies yet. Returns whether
    /// anything changed, so the caller can persist it.
    /// </summary>
    public static bool MigrateLegacy(Release release)
    {
        if (!release.IsBoxset || release.Movies.Count > 0) return false;

        var movies = Derive(release);
        if (movies.Count == 0) return false;

        release.Movies = movies;
        var byName = movies.ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var title in release.Discs.SelectMany(d => d.Titles))
        {
            var key = title.Type == "MainMovie" && !string.IsNullOrWhiteSpace(title.DiscDbName)
                ? BaseName(title.DiscDbName!)
                : title.MovieName;
            title.MovieId = key is not null && byName.TryGetValue(key, out var m) ? m.Id : null;
        }
        return true;
    }

    /// <summary>
    /// The movie of the set a disc belongs to, for routing the disc into that movie's contribution.
    /// Prefers the explicit <see cref="ReleaseTitle.MovieId"/> assignment (its first MainMovie, else any
    /// assigned title); falls back to the legacy name match (MainMovie base name, else an extra's
    /// <see cref="ReleaseTitle.MovieName"/>). Null when nothing on the disc identifies one.
    /// </summary>
    public static BoxsetMovie? OwnerOf(Release release, ReleaseDisc disc)
    {
        var movies = Movies(release);

        // New model: the disc's first MainMovie assignment, else any assigned title.
        var mainAssigned = disc.Titles.FirstOrDefault(t => t.Included && t.Type == "MainMovie" && t.MovieId is not null)
            ?? disc.Titles.FirstOrDefault(t => t.Included && t.MovieId is not null);
        if (mainAssigned?.MovieId is { } id && movies.FirstOrDefault(m => m.Id == id) is { } owner)
            return owner;

        // Legacy fallback: match by name.
        var main = disc.Titles.FirstOrDefault(t =>
            t.Included && t.Type == "MainMovie" && !string.IsNullOrWhiteSpace(t.DiscDbName));
        if (main is not null)
            return movies.FirstOrDefault(m => m.Name.Equals(BaseName(main.DiscDbName!), StringComparison.OrdinalIgnoreCase));

        var assigned = disc.Titles
            .Where(t => t.Included && !string.IsNullOrWhiteSpace(t.MovieName))
            .Select(t => t.MovieName!)
            .FirstOrDefault();
        return assigned is not null
            ? movies.FirstOrDefault(m => m.Name.Equals(assigned, StringComparison.OrdinalIgnoreCase))
            : null;
    }

    /// <summary>The movie identity behind a MainMovie name: the trailing cut parenthetical stripped
    /// ("Daddy's Home 2 (Extended)" → "Daddy's Home 2"); a bare name passes through.</summary>
    public static string BaseName(string name)
    {
        var trimmed = name.Trim();
        var match = TrailingParenthetical().Match(trimmed);
        if (!match.Success) return trimmed;
        var prefix = trimmed[..match.Index].Trim();
        return prefix.Length > 0 ? prefix : trimmed;
    }

    [GeneratedRegex(@"\(([^()]+)\)$")]
    private static partial Regex TrailingParenthetical();
}
