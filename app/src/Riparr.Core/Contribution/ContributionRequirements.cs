using System.Globalization;
using Riparr.Core.Releases;

namespace Riparr.Core.Contribution;

/// <summary>
/// The release details TheDiscDB requires before a contribution. Its own form (TheDiscDb/web
/// <c>ReleaseDetailInput</c>) marks UPC/EAN, release date, front image, release title and release slug
/// required, after the title is picked on TMDB. Riparr derives the slug from the year and format, so it
/// needs the year; the API accepts blanks here, but the contribution would come back from review.
/// </summary>
public static class ContributionRequirements
{
    /// <summary>The missing fields, by their label in Riparr's editor; empty when the release can be submitted.
    /// Locale and region code are optional (left blank when nothing on the disc or UPC says), but one that is set
    /// and malformed is listed: TheDiscDB stores whatever it's sent, so a bad value is stopped here rather than
    /// cleaned up there.</summary>
    public static IReadOnlyList<string> Missing(Release release)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(release.MediaTitle)) missing.Add("Title");
        if (release.IsBoxset)
        {
            // Each movie is contributed under its own TMDB title; the set itself has none.
            if (BoxsetMovies.Movies(release) is var movies
                && (movies.Count == 0 || movies.Any(m => m.Year is null || string.IsNullOrWhiteSpace(m.TmdbId))))
                missing.Add("a year and TMDB id for every movie in the set");
        }
        else
        {
            if (release.Year is null) missing.Add("Year");
            if (string.IsNullOrWhiteSpace(release.TmdbId)) missing.Add("TMDB id");
        }
        if (string.IsNullOrWhiteSpace(release.Upc)) missing.Add("UPC");
        if (!DateTime.TryParse(release.ReleaseDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) missing.Add("Release date");
        if (string.IsNullOrWhiteSpace(release.CoverUrl)) missing.Add("Cover image");
        if (ContributionPlanBuilder.ResolveLocale(release) is { } locale && !ReleaseRegionChoices.IsValidLocale(locale))
            missing.Add("Locale");
        if (ContributionPlanBuilder.ResolveRegionCode(release) is { } region && !ReleaseRegionChoices.IsValidRegionCode(region))
            missing.Add("Region code");
        return missing;
    }

    /// <summary>"Title, UPC and Cover image".</summary>
    public static string Describe(IReadOnlyList<string> missing) => missing.Count switch
    {
        0 => "",
        1 => missing[0],
        _ => $"{string.Join(", ", missing.Take(missing.Count - 1))} and {missing[^1]}",
    };
}
