using System.Text;
using System.Text.RegularExpressions;
using Riparr.Core.Models;

namespace Riparr.Core.Contribution;

/// <summary>
/// The hand-off view model for contributing a scanned disc to TheDiscDB. Everything here is derived
/// from a completed <see cref="ScanResult"/> so the UI can show copy-ready values for the website's
/// create/identify steps and auto-upload the raw MakeMKV log. The site re-parses the uploaded log to
/// extract tracks and recompute the hash, so this carries no track data.
/// </summary>
public sealed record ContributionPlan(
    string ContributeUrl,
    string? MediaTitle,
    int? Year,
    string? Upc,
    string? Asin,
    string? RegionCode,
    string? Locale,
    string? ReleaseTitle,
    string? ReleaseSlug,
    string? ReleaseDate,
    string? CoverUrl,
    string DiscName,
    string DiscFormat,
    string DiscSlug,
    string ContentHash,
    IReadOnlyList<ContributionItem> Items,
    string SummaryText,
    // Identity for the automated createContribution mutation. ExternalId is the TMDB id and
    // ExternalProvider is "TMDB"; both null when the release was never DiscDB-matched (automated submit
    // then can't run until the user supplies a TMDB id). MediaType is DiscDB's "Movie"/"Series".
    string? ExternalId = null,
    string? ExternalProvider = null,
    string? MediaType = null,
    // Box set: the TheDiscDB boxset (encoded) id this contribution belongs to — passed as the
    // optional boxsetId on createContribution so the per-movie contributions link into one set.
    string? BoxsetId = null);

/// <summary>The createBoxset payload for a box-set release: set-level identity only — a boxset has
/// no external (TMDB) id of its own; each member movie's contribution carries one.</summary>
public sealed record BoxsetPlan(
    string Title,
    string Slug,
    string? Upc,
    string? Asin,
    string? ReleaseDate,
    int? Year,
    string? Locale,
    string? RegionCode,
    string? CoverUrl);

/// <summary>One title to be identified on the contributed disc, with its disc-summary "Type".</summary>
public sealed record ContributionItem(
    int Index,
    string Name,
    string Type,
    string SourceFile,
    string Duration,
    string DisplaySize,
    long Size,
    int Chapters,
    int SegmentCount,
    string SegmentMap,
    int? Season,
    int? Episode);

/// <summary>Builds a <see cref="ContributionPlan"/> hand-off view model from a persisted release.</summary>
public static partial class ContributionPlanBuilder
{
    /// <summary>
    /// Build the hand-off plan from a persisted <see cref="Releases.Release"/> + one of its discs. Used by
    /// the Contributions page so the user can submit after watching + naming, with the disc no longer
    /// inserted (the raw log is cached on the release disc). The DiscDB name is <see cref="Releases.ReleaseTitle.DiscDbName"/>.
    /// </summary>
    public static ContributionPlan BuildFromRelease(Releases.Release release, Releases.ReleaseDisc disc, string baseUrl)
    {
        var items = disc.Titles
            .Where(t => t.Included)
            .OrderBy(t => t.Index)
            .Select(t => new ContributionItem(
                Index: t.Index,
                Name: !string.IsNullOrWhiteSpace(t.DiscDbName) ? t.DiscDbName! : $"Title {t.Index:00}",
                Type: !string.IsNullOrWhiteSpace(t.Type) ? t.Type : "Extra",
                SourceFile: t.SourceFile,
                Duration: t.Duration,
                DisplaySize: t.DisplaySize,
                Size: t.Size,
                Chapters: t.Chapters,
                SegmentCount: SegmentCount(t.SegmentMap),
                SegmentMap: t.SegmentMap,
                Season: t.Season,
                Episode: t.Episode))
            .ToList();

        return new ContributionPlan(
            ContributeUrl: $"{baseUrl.TrimEnd('/')}/contribute",
            MediaTitle: release.MediaTitle,
            Year: release.Year,
            Upc: release.Upc,
            // A label-tier release carries synthetic identity keys (a "LABEL-<name>" ASIN and a
            // "<name> (Label)" title) that aren't real DiscDB/Amazon metadata, so never offer them as
            // copy-ready values on the site — the user fills those in there.
            Asin: Releases.LabelRelease.IsSyntheticAsin(release.Asin) ? null : release.Asin,
            RegionCode: release.RegionCode,
            Locale: release.Locale,
            ReleaseTitle: Releases.LabelRelease.IsSyntheticTitle(release.ReleaseTitle) ? null : release.ReleaseTitle,
            ReleaseSlug: !string.IsNullOrWhiteSpace(release.ReleaseSlug)
                ? release.ReleaseSlug
                : BuildReleaseSlug(release.Year, disc.Format, release.Locale, release.RegionCode),
            ReleaseDate: release.ReleaseDate,
            CoverUrl: release.CoverUrl,
            DiscName: !string.IsNullOrWhiteSpace(disc.DiscName) ? disc.DiscName : $"Disc {disc.DiscNumber}",
            DiscFormat: disc.Format,
            DiscSlug: !string.IsNullOrWhiteSpace(disc.Slug) && !IsLegacyAutoSlug(disc.Slug)
                ? disc.Slug
                // Season-shaped slugs are for TV only — a movie disc with stray Season values still
                // gets the movie form (bd / bd-d02).
                : BuildDiscSlug(disc.Format, release.IsSeries ? DiscSeason(disc) : null, disc.DiscNumber, release.DiscCount),
            ContentHash: disc.ContentHash,
            Items: items,
            SummaryText: BuildSummary(items),
            ExternalId: !string.IsNullOrWhiteSpace(release.TmdbId) ? release.TmdbId : null,
            ExternalProvider: !string.IsNullOrWhiteSpace(release.TmdbId) ? "TMDB" : null,
            MediaType: release.MediaType);
    }

    /// <summary>
    /// Build the plan for one disc of a box-set release, contributed under a specific movie of the
    /// set: the contribution identity (title/year/TMDB id) is the <paramref name="movie"/>'s — not
    /// the set's — and <paramref name="boxsetId"/> links it into the boxset draft.
    /// </summary>
    public static ContributionPlan BuildFromReleaseForMovie(
        Releases.Release release, Releases.ReleaseDisc disc, Releases.BoxsetMovie movie, string? boxsetId, string baseUrl)
    {
        var plan = BuildFromRelease(release, disc, baseUrl);
        return plan with
        {
            MediaTitle = movie.Name,
            Year = movie.Year,
            ExternalId = !string.IsNullOrWhiteSpace(movie.TmdbId) ? movie.TmdbId : null,
            ExternalProvider = !string.IsNullOrWhiteSpace(movie.TmdbId) ? "TMDB" : null,
            MediaType = "Movie",
            BoxsetId = boxsetId,
        };
    }

    /// <summary>The createBoxset payload for a box-set release (set-level identity only).</summary>
    public static BoxsetPlan BuildBoxsetPlan(Releases.Release release)
    {
        var title = release.MediaTitle ?? release.ReleaseTitle ?? "Untitled box set";
        return new BoxsetPlan(
            Title: title,
            Slug: !string.IsNullOrWhiteSpace(release.ReleaseSlug) ? release.ReleaseSlug : Slugify(title),
            Upc: release.Upc,
            Asin: Releases.LabelRelease.IsSyntheticAsin(release.Asin) ? null : release.Asin,
            ReleaseDate: release.ReleaseDate,
            Year: release.Year,
            Locale: release.Locale,
            RegionCode: release.RegionCode,
            CoverUrl: release.CoverUrl);
    }

    /// <summary>Render a <c>discNN-summary.txt</c>-style block the user can paste into the site.</summary>
    public static string BuildSummary(IReadOnlyList<ContributionItem> items)
    {
        var sb = new StringBuilder();
        foreach (var it in items)
        {
            sb.Append("Name: ").Append(it.Name).Append('\n');
            sb.Append("Source file name: ").Append(it.SourceFile).Append('\n');
            sb.Append("Duration: ").Append(it.Duration).Append('\n');
            sb.Append("Chapters count: ").Append(it.Chapters).Append('\n');
            sb.Append("Size: ").Append(it.DisplaySize).Append('\n');
            sb.Append("Segment count: ").Append(it.SegmentCount).Append('\n');
            sb.Append("Segment Map: ").Append(it.SegmentMap).Append('\n');
            sb.Append("Type: ").Append(it.Type).Append('\n');
            if (it.Season is int s) sb.Append("Season: ").Append(s).Append('\n');
            if (it.Episode is int e) sb.Append("Episode: ").Append(e).Append('\n');
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n') + "\n";
    }

    // Source files are .mpls on Blu-ray/UHD and .vob/.ifo on DVD. We can't tell BD from UHD here, so
    // default to Blu-ray; the user picks the exact format on the site.
    public static string GuessFormat(DiscInfo disc)
    {
        var anyDvd = disc.Titles.Any(t => t.SourceFile.EndsWith(".vob", StringComparison.OrdinalIgnoreCase)
            || t.SourceFile.EndsWith(".ifo", StringComparison.OrdinalIgnoreCase));
        return anyDvd ? "DVD" : "Blu-ray";
    }

    private static int SegmentCount(string segmentMap) =>
        string.IsNullOrWhiteSpace(segmentMap)
            ? 0
            : segmentMap.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;

    /// <summary>lowercase, non-alphanumeric runs → single hyphen, trimmed (e.g. "4K UHD" → "4k-uhd").</summary>
    public static string Slugify(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return NonAlphaNumeric().Replace(value.ToLowerInvariant(), "-").Trim('-');
    }

    /// <summary>TheDiscDb's disc-type abbreviation per discussion #59: "Blu-ray" → "bd",
    /// "4K UHD" → "4k", "DVD" → "dvd". Unknown formats fall back to <see cref="Slugify"/>.</summary>
    public static string FormatCode(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        "blu-ray" or "bluray" or "bd" => "bd",
        "4k uhd" or "4k" or "uhd" => "4k",
        "dvd" => "dvd",
        _ => Slugify(format),
    };

    /// <summary>
    /// Convention disc slug (discussion #59): a TV disc is <c>{code}-sXXdYY</c> (e.g. <c>bd-s01d01</c>);
    /// a disc without a season is the bare format code — with a <c>-dYY</c> suffix in a multi-disc set,
    /// since disc slugs must stay unique within the release.
    /// </summary>
    public static string BuildDiscSlug(string? format, int? season, int discNumber, int discCount)
    {
        var code = FormatCode(format);
        if (code.Length == 0) return "";
        return season is int s ? $"{code}-s{s:00}d{discNumber:00}"
            : discCount > 1 ? $"{code}-d{discNumber:00}"
            : code;
    }

    /// <summary>
    /// Convention release slug (discussion #59): <c>{year}-{code}-{country}</c> (e.g. <c>2010-bd-us</c>),
    /// dropping the parts that aren't known — the country comes from the locale's region subtag
    /// ("en-us" → "us") or a two-letter region code. Without a year (nothing convention-shaped is
    /// possible) this falls back to the bare format slug, matching the old default.
    /// </summary>
    public static string BuildReleaseSlug(int? year, string? format, string? locale, string? regionCode)
    {
        if (year is not int y) return Slugify(format);
        var parts = new List<string> { y.ToString() };
        if (FormatCode(format) is { Length: > 0 } code) parts.Add(code);
        if (CountryCode(locale, regionCode) is { } country) parts.Add(country);
        return string.Join('-', parts);
    }

    /// <summary>The disc's single season when every included title that has one agrees; else null
    /// (season-less extras don't break the derivation, mixed-season discs do).</summary>
    public static int? DiscSeason(Releases.ReleaseDisc disc)
    {
        var seasons = disc.Titles
            .Where(t => t.Included && t.Season is not null)
            .Select(t => t.Season!.Value)
            .Distinct()
            .ToList();
        return seasons.Count == 1 ? seasons[0] : null;
    }

    /// <summary>Pre-convention auto-slugs (bare <see cref="Slugify"/> of the format) that used to be
    /// stamped on every disc. Treated as "no user value" so those discs pick up the new defaults.</summary>
    public static bool IsLegacyAutoSlug(string? slug) => slug is "blu-ray" or "4k-uhd" or "dvd";

    /// <summary>Whether a release slug matches the discussion #59 convention
    /// (<c>year-disctype[-countrycode]</c>, e.g. <c>2010-bd-uk</c>). Advisory only — the site accepts
    /// any slug, so the UI warns on a mismatch rather than blocking. Blank passes (default derives).</summary>
    public static bool IsConventionReleaseSlug(string? slug) =>
        string.IsNullOrWhiteSpace(slug) || ConventionReleaseSlug().IsMatch(slug.Trim());

    /// <summary>Whether a disc slug matches the discussion #59 convention (<c>bd-s01d01</c> for TV,
    /// <c>bd-d02</c> / bare <c>bd</c>/<c>4k</c>/<c>dvd</c> otherwise). Advisory only; blank passes.</summary>
    public static bool IsConventionDiscSlug(string? slug) =>
        string.IsNullOrWhiteSpace(slug) || ConventionDiscSlug().IsMatch(slug.Trim());

    [GeneratedRegex(@"^\d{4}-(bd|4k|dvd)(-[a-z]{2})?$")]
    private static partial Regex ConventionReleaseSlug();

    [GeneratedRegex(@"^(bd|4k|dvd)(-s\d{2}d\d{2}|-d\d{2})?$")]
    private static partial Regex ConventionDiscSlug();

    // "en-us"/"en_US" → "us"; else a bare two-letter region code ("US") — Blu-ray letters ("A") and
    // DVD digits ("1") don't qualify. Null when no country can be derived.
    private static string? CountryCode(string? locale, string? regionCode)
    {
        var subtags = locale?.Split('-', '_') ?? [];
        if (subtags.Length > 1
            && subtags[^1] is { Length: 2 } region && region.All(char.IsAsciiLetter))
        {
            return region.ToLowerInvariant();
        }
        return regionCode?.Trim() is { Length: 2 } rc && rc.All(char.IsAsciiLetter)
            ? rc.ToLowerInvariant()
            : null;
    }

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonAlphaNumeric();
}
