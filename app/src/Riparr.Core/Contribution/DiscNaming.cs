using System.Text.RegularExpressions;
using Riparr.Core.Releases;

namespace Riparr.Core.Contribution;

/// <summary>A disc's suggested name and slug on TheDiscDB.</summary>
public sealed record DiscNameSuggestion(string Name, string Slug);

/// <summary>
/// How TheDiscDB's catalogue names a release's discs, for the naming grid's suggestions. Movies go by
/// format ("Blu-ray" / <c>blu-ray</c>, "4K" / <c>4k</c>, "DVD" / <c>dvd</c>). TV discs go by their place
/// in the set: a one-season set is "Disc 2" / <c>disc-2</c> (The Simpsons Season 20); a set spanning
/// seasons is "Season 1 Disc 2" / <c>s01d02</c> (Smallville: The Complete Series). The disc number comes
/// from the disc's label when it has one ("SMALLVILLE SEASON 3 DISC 2"), since Riparr numbers discs in
/// the order they were ripped.
/// </summary>
public static partial class DiscNaming
{
    /// <summary>The suggestion for a TV disc, or null for a movie release (its format-based default slug
    /// already follows the catalogue).</summary>
    public static DiscNameSuggestion? Suggest(Release release, ReleaseDisc disc)
    {
        if (!release.IsSeries) return null;
        var (season, number) = FromLabel(disc.DiscName);
        var discNumber = number ?? disc.DiscNumber;
        var seasons = release.Discs.Select(d => FromLabel(d.DiscName).Season).OfType<int>().Distinct().Count();
        return seasons > 1 && season is int s
            ? new DiscNameSuggestion($"Season {s} Disc {discNumber}", $"s{s:00}d{discNumber:00}")
            : new DiscNameSuggestion($"Disc {discNumber}", $"disc-{discNumber}");
    }

    /// <summary>The season and disc numbers a disc label states ("SMALLVILLE SEASON 3 DISC 2", "FRIENDS_S1_D2"),
    /// each null when it doesn't say.</summary>
    public static (int? Season, int? Disc) FromLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return (null, null);
        var text = label.Replace('_', ' ');
        var season = SeasonPart().Match(text);
        var disc = DiscPart().Match(text);
        return (season.Success ? int.Parse(season.Groups[1].Value) : null,
                disc.Success ? int.Parse(disc.Groups[1].Value) : null);
    }

    [GeneratedRegex(@"\b(?:season|s)\s*0*(\d{1,2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonPart();

    [GeneratedRegex(@"\b(?:disc|disk|d)\s*0*(\d{1,2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex DiscPart();
}
