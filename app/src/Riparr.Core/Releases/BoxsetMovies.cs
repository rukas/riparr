using System.Text.RegularExpressions;

namespace Riparr.Core.Releases;

/// <summary>One movie of a user-asserted box set, derived from its MainMovie title rows.
/// <paramref name="TmdbId"/>/<paramref name="ContributionId"/> come from whichever of the movie's
/// rows carries them (the TMDB id is required for the automated per-movie contribution).</summary>
public sealed record BoxsetMovie(string Name, int? Year, string? TmdbId = null, string? ContributionId = null);

/// <summary>
/// Derives the distinct movies of an unmatched box-set release from its included MainMovie titles:
/// the movie's identity is the title name with any trailing cut parenthetical stripped (per the
/// contribution convention "Movie Title (Director's Cut)"), so several cuts of the same movie
/// collapse into one movie; the year comes from any of its rows carrying one.
/// </summary>
public static partial class BoxsetMovies
{
    public static IReadOnlyList<BoxsetMovie> Movies(Release release) =>
        [.. release.Discs
            .SelectMany(d => d.Titles)
            .Where(t => t.Included && t.Type == "MainMovie" && !string.IsNullOrWhiteSpace(t.DiscDbName))
            .GroupBy(t => BaseName(t.DiscDbName!), StringComparer.OrdinalIgnoreCase)
            .Select(g => new BoxsetMovie(
                g.Key,
                g.Select(t => t.MovieYear).FirstOrDefault(y => y is not null),
                g.Select(t => t.MovieTmdbId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)),
                g.Select(t => t.MovieContributionId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id))))];

    /// <summary>
    /// The movie of the set a disc belongs to, for routing the disc into that movie's contribution:
    /// the disc's first MainMovie's movie; for a bonus disc (no main feature) the movie its extras
    /// are assigned to; null when nothing on the disc identifies one (caller picks a default).
    /// </summary>
    public static BoxsetMovie? OwnerOf(Release release, ReleaseDisc disc)
    {
        var movies = Movies(release);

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
