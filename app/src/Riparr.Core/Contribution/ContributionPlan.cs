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
    // Box set: the TheDiscDB boxset (encoded) id this contribution belongs to - passed as the
    // optional boxsetId on createContribution so the per-movie contributions link into one set.
    string? BoxsetId = null,
    // The back of the box (a stored photo or a remote URL); optional on TheDiscDB.
    string? BackCoverUrl = null);

/// <summary>A value worked out from evidence rather than typed, and where it came from ("the DVD", "the UPC
/// (the UK)"), so the editor can say so.</summary>
public sealed record DerivedValue(string Value, string Source);

/// <summary>The createBoxset payload for a box-set release: set-level identity only - a boxset has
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

/// <summary>One title to be identified on the contributed disc, with its disc-summary "Type".
/// <see cref="ChapterNames"/> names every chapter (chapter 1 first) of a title split into episodes, so
/// the submission records where each episode starts; null for any other title.</summary>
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
    int? Episode,
    IReadOnlyList<string>? ChapterNames = null);

/// <summary>Builds a <see cref="ContributionPlan"/> hand-off view model from a persisted release.</summary>
public static partial class ContributionPlanBuilder
{
    /// <summary>
    /// Build the hand-off plan from a persisted <see cref="Releases.Release"/> + one of its discs. Used by
    /// the Contributions page so the user can submit after watching + naming, with the disc no longer
    /// inserted (the raw log is cached on the release disc). The DiscDB name is <see cref="Releases.ReleaseTitle.DiscDbName"/>.
    /// </summary>
    public static ContributionPlan BuildFromRelease(
        Releases.Release release, Releases.ReleaseDisc disc, string baseUrl)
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
                Episode: t.Episode,
                ChapterNames: Splitting.TitleSplit.ChapterNames(t)))
            .ToList();

        return new ContributionPlan(
            ContributeUrl: $"{baseUrl.TrimEnd('/')}/contribute",
            MediaTitle: release.MediaTitle,
            Year: release.Year,
            Upc: release.Upc,
            // A label-tier release carries synthetic identity keys (a "LABEL-<name>" ASIN and a
            // "<name> (Label)" title) that aren't real DiscDB/Amazon metadata, so never offer them as
            // copy-ready values on the site - the user fills those in there.
            Asin: Releases.LabelRelease.IsSyntheticAsin(release.Asin) ? null : release.Asin,
            RegionCode: ResolveRegionCode(release),
            Locale: ResolveLocale(release),
            ReleaseTitle: Releases.LabelRelease.IsSyntheticTitle(release.ReleaseTitle)
                ? DefaultReleaseTitle(release)
                : release.ReleaseTitle ?? DefaultReleaseTitle(release),
            ReleaseSlug: !string.IsNullOrWhiteSpace(release.ReleaseSlug)
                ? release.ReleaseSlug
                : DefaultReleaseSlug(release),
            ReleaseDate: release.ReleaseDate,
            CoverUrl: release.CoverUrl,
            DiscName: !string.IsNullOrWhiteSpace(disc.DiscName) ? disc.DiscName : $"Disc {disc.DiscNumber}",
            DiscFormat: disc.Format,
            DiscSlug: !string.IsNullOrWhiteSpace(disc.Slug) && !IsLegacyAutoSlug(disc.Slug)
                ? disc.Slug
                : DiscNaming.Suggest(release, disc)?.Slug ?? BuildDiscSlug(disc.Format, SameFormatOrdinal(release, disc)),
            ContentHash: disc.ContentHash,
            Items: items,
            SummaryText: BuildSummary(items),
            ExternalId: !string.IsNullOrWhiteSpace(release.TmdbId) ? release.TmdbId : null,
            ExternalProvider: !string.IsNullOrWhiteSpace(release.TmdbId) ? "TMDB" : null,
            MediaType: release.MediaType,
            BackCoverUrl: release.BackCoverUrl);
    }

    /// <summary>
    /// Build the plan for one disc of a box-set release, contributed under a specific movie of the
    /// set: the contribution identity (title/year/TMDB id) is the <paramref name="movie"/>'s - not
    /// the set's - and <paramref name="boxsetId"/> links it into the boxset draft.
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
            Locale: ResolveLocale(release),
            RegionCode: ResolveRegionCode(release),
            CoverUrl: release.CoverUrl);
    }

    /// <summary>The locale to submit, normalized: the release's own (TheDiscDB's, or typed), else what the discs
    /// or UPC say (<see cref="DerivedLocale"/>), else nothing - TheDiscDB accepts a blank, and a blank is better
    /// than a guess. A typed value may be malformed; <see cref="ContributionRequirements"/> catches that.</summary>
    public static string? ResolveLocale(Releases.Release release) =>
        ReleaseRegionChoices.NormalizeLocale(release.Locale) ?? DerivedLocale(release)?.Value;

    /// <summary>The region code to submit: the release's own, else what the discs or UPC say
    /// (<see cref="DerivedRegionCode"/>), else nothing.</summary>
    public static string? ResolveRegionCode(Releases.Release release) =>
        ReleaseRegionChoices.NormalizeRegionCode(release.RegionCode) ?? DerivedRegionCode(release)?.Value;

    /// <summary>The locale the evidence gives: the one country every read DVD carries ratings for, else the
    /// country of the UPC's GS1 prefix (checked digit only). Null when neither names a country with one main
    /// language.</summary>
    public static DerivedValue? DerivedLocale(Releases.Release release)
    {
        if (DvdRatingCountry(release) is { Locale: { } dvdLocale } dvd)
            return new(dvdLocale, $"the DVD's ratings ({dvd.Name})");
        return ReleaseMarkets.ForUpc(release.Upc) is { Locale: { } upcLocale } upc
            ? new(upcLocale, $"the UPC ({upc.Name})")
            : null;
    }

    /// <summary>The region code the evidence gives: the DVDs' own region mask, else the market the DVDs' ratings
    /// or the UPC name (that country's DVD region number, which is how the catalogue writes Blu-ray releases too).</summary>
    public static DerivedValue? DerivedRegionCode(Releases.Release release)
    {
        if (DvdRegionCode(release) is { } dvdRegion) return new(dvdRegion, "the DVD");
        if (DvdRatingCountry(release) is { } dvd) return new(dvd.RegionCode, $"the DVD's ratings ({dvd.Name})");
        return ReleaseMarkets.ForUpc(release.Upc) is { } upc ? new(upc.RegionCode, $"the UPC ({upc.Name})") : null;
    }

    // The single country the release's DVDs carry parental ratings for, when they agree on exactly one.
    private static ReleaseMarket? DvdRatingCountry(Releases.Release release) =>
        release.Discs.Select(d => d.Hints?.Dvd?.RatingCountries).OfType<IReadOnlyList<string>>()
            .SelectMany(c => c).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is [var only]
            ? ReleaseMarkets.ForCountry(only)
            : null;

    /// <summary>The region the release's DVDs carry (read from VIDEO_TS.IFO at scan time), when every DVD that
    /// was read agrees; else null. Blu-ray region locks live in the disc's programs, not a file we can read.</summary>
    public static string? DvdRegionCode(Releases.Release release) =>
        release.Discs.Select(d => d.Hints?.Dvd?.RegionCode).OfType<string>().Distinct().ToList() is [var only]
            ? only
            : null;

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

    // Used only when the disc's folders couldn't be read. MakeMKV's own disc type comes first. Without it,
    // source files are .mpls on Blu-ray/UHD and .vob/.ifo on DVD - but MakeMKV usually gives DVD titles no
    // source file at all, so standard-definition video (576 lines or fewer) also means DVD. We can't tell
    // BD from UHD here, so anything else is Blu-ray; the user picks the exact format on Review.
    public static string GuessFormat(DiscInfo disc)
    {
        if (disc.Type is "DVD" or "Blu-ray") return disc.Type;
        var anyDvd = disc.Titles.Any(t => t.SourceFile.EndsWith(".vob", StringComparison.OrdinalIgnoreCase)
            || t.SourceFile.EndsWith(".ifo", StringComparison.OrdinalIgnoreCase));
        if (anyDvd) return "DVD";
        var anyBluRay = disc.Titles.Any(t => t.SourceFile.EndsWith(".mpls", StringComparison.OrdinalIgnoreCase)
            || t.SourceFile.EndsWith(".m2ts", StringComparison.OrdinalIgnoreCase));
        if (anyBluRay) return "Blu-ray";
        return disc.Titles.SelectMany(t => t.Tracks).Any(IsStandardDefinitionVideo) ? "DVD" : "Blu-ray";
    }

    private static bool IsStandardDefinitionVideo(LocalTrack track)
    {
        if (track.Type != TrackType.Video) return false;
        var parts = track.VideoSize.Split('x');
        return parts.Length == 2 && int.TryParse(parts[1], out var lines) && lines is > 0 and <= 576;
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

    /// <summary>The disc-format token TheDiscDb's real catalogue uses in slugs: "Blu-ray" → "blu-ray"
    /// (the full word - the "bd" short code discussion #59 proposed appears in under 1% of releases),
    /// "4K UHD" → "4k", "DVD" → "dvd". Unknown formats fall back to <see cref="Slugify"/>.</summary>
    public static string FormatCode(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        "blu-ray" or "bluray" or "bd" => "blu-ray",
        "4k uhd" or "4k" or "uhd" => "4k",
        "dvd" => "dvd",
        _ => Slugify(format),
    };

    /// <summary>
    /// Convention disc slug, matching the catalogue: the bare format token for the first disc of a format
    /// (<c>blu-ray</c>, <c>4k</c>, <c>dvd</c>), then <c>-2</c>, <c>-3</c>, … for each further disc of the
    /// same format (disc slugs must stay unique within the release). <paramref name="ordinalWithinFormat"/>
    /// is the disc's 1-based position among same-format discs - see <see cref="SameFormatOrdinal"/>.
    /// </summary>
    public static string BuildDiscSlug(string? format, int ordinalWithinFormat)
    {
        var code = FormatCode(format);
        if (code.Length == 0) return "";
        return ordinalWithinFormat > 1 ? $"{code}-{ordinalWithinFormat}" : code;
    }

    /// <summary>The disc's 1-based position among the release's discs of the same format (by
    /// <see cref="FormatCode"/>), ordered by disc number - so three Blu-rays slug as blu-ray / blu-ray-2 /
    /// blu-ray-3, while a 4K + Blu-ray release keeps each disc's slug bare (4k, blu-ray).</summary>
    public static int SameFormatOrdinal(Releases.Release release, Releases.ReleaseDisc disc)
    {
        var code = FormatCode(disc.Format);
        return release.Discs.Count(d => FormatCode(d.Format) == code && d.DiscNumber < disc.DiscNumber) + 1;
    }

    /// <summary>
    /// Convention release slug, matching the catalogue: <c>{year}-{format}</c> (e.g. <c>2016-blu-ray</c>,
    /// <c>2020-4k</c>). No country code - real slugs almost never carry one (~1%). Without a year (nothing
    /// convention-shaped is possible) this falls back to the bare format slug, matching the old default.
    /// </summary>
    public static string BuildReleaseSlug(int? year, string? format)
    {
        if (year is not int y) return Slugify(format);
        return FormatCode(format) is { Length: > 0 } code ? $"{y}-{code}" : y.ToString();
    }

    /// <summary>The convention release slug a blank slug derives, following <see cref="DefaultReleaseTitle"/>:
    /// <c>{year}-{formats}</c> with every disc format in the set (<c>2010-blu-ray-dvd</c>,
    /// <c>2020-4k-blu-ray</c>), <c>{year}-season-N-{formats}</c> for a one-season TV set, and
    /// <c>{year}-multi-aspect-dvd</c> for a multi-aspect DVD. Without a year it's the bare remainder.</summary>
    public static string DefaultReleaseSlug(Releases.Release release)
    {
        string rest;
        if (Releases.MultiAspect.IsMultiAspectDvd(release)) rest = Releases.MultiAspect.ReleaseSlugFormat;
        else
        {
            var formats = string.Join("-", ReleaseFormats(release).Select(FormatCode));
            rest = ReleaseSeason(release) is int season ? $"season-{season}-{formats}".TrimEnd('-') : formats;
        }
        return ReleaseSlugYear(release) is int y ? (rest.Length > 0 ? $"{y}-{rest}" : y.ToString()) : rest;
    }

    /// <summary>The release title to submit when the release has none of its own, in the catalogue's style:
    /// the set's disc formats, best first (<c>Blu-ray + DVD</c>, <c>4K UHD + Blu-ray</c>), prefixed with the
    /// season for a one-season TV set (<c>Season 1 DVD</c>); "Multi-Aspect DVD" for a multi-aspect DVD.
    /// Null when no disc has a format.</summary>
    public static string? DefaultReleaseTitle(Releases.Release release)
    {
        if (Releases.MultiAspect.IsMultiAspectDvd(release)) return Releases.MultiAspect.ReleaseTitle;
        var formats = ReleaseFormats(release).Select(FormatTitle).ToList();
        if (formats.Count == 0) return null;
        var title = string.Join(" + ", formats);
        return ReleaseSeason(release) is int season ? $"Season {season} {title}" : title;
    }

    // The release's distinct disc formats, best first (4K, Blu-ray, DVD, then anything else as found).
    private static IEnumerable<string> ReleaseFormats(Releases.Release release) =>
        release.Discs.OrderBy(d => d.DiscNumber)
            .Select(d => d.Format?.Trim())
            .Where(f => !string.IsNullOrEmpty(f))
            .DistinctBy(f => FormatCode(f))
            .OrderBy(f => FormatCode(f) switch { "4k" => 0, "blu-ray" => 1, "dvd" => 2, _ => 3 })!;

    // How a format reads in a release title: the catalogue writes "4K UHD", "Blu-ray", "DVD".
    private static string FormatTitle(string format) => FormatCode(format) switch
    {
        "4k" => "4K UHD",
        "blu-ray" => "Blu-ray",
        "dvd" => "DVD",
        _ => format,
    };

    // A TV set's single season, when every disc that knows its season agrees; else null.
    private static int? ReleaseSeason(Releases.Release release)
    {
        if (!release.IsSeries) return null;
        var seasons = release.Discs.Select(DiscSeason).OfType<int>().Distinct().ToList();
        return seasons.Count == 1 ? seasons[0] : null;
    }

    /// <summary>
    /// The year the convention release slug should carry: the year of this edition's <em>release date</em>
    /// (e.g. a 2016 Blu-ray of a 1982 film → <c>2016-blu-ray</c>), not the film's production year. Falls
    /// back to <see cref="Releases.Release.Year"/> only when no release date is set, so a slug default is
    /// still produced.
    /// </summary>
    public static int? ReleaseSlugYear(Releases.Release release) =>
        (DateTimeOffset.TryParse(release.ReleaseDate, out var d) ? d.Year : (int?)null) ?? release.Year;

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

    /// <summary>Whether a release slug looks convention-shaped for the catalogue: it starts with the release
    /// year and names the disc format somewhere (an edition may sit between, e.g.
    /// <c>2019-criterion-blu-ray</c>, <c>2022-4k-steelbook</c>). Advisory only - the site accepts any slug,
    /// so the UI warns on a mismatch rather than blocking. Blank passes (the default derives one).</summary>
    public static bool IsConventionReleaseSlug(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return true;
        var s = slug.Trim();
        return LeadingYear().IsMatch(s) && FormatToken().IsMatch(s);
    }

    /// <summary>Whether a disc slug looks convention-shaped: a format token (<c>blu-ray</c>/<c>4k</c>/
    /// <c>dvd</c>, or the legacy <c>bd</c>), optionally suffixed with a disc ordinal (<c>-2</c>) or the
    /// discussion-#59 TV form (<c>-s01d01</c>/<c>-d02</c>). Advisory only; blank passes.</summary>
    public static bool IsConventionDiscSlug(string? slug) =>
        string.IsNullOrWhiteSpace(slug) || ConventionDiscSlug().IsMatch(slug.Trim());

    [GeneratedRegex(@"^\d{4}-")]
    private static partial Regex LeadingYear();

    [GeneratedRegex(@"(^|-)(blu-ray|bluray|bd|4k|uhd|dvd)(-|$)", RegexOptions.IgnoreCase)]
    private static partial Regex FormatToken();

    // Format slugs (dvd, blu-ray-2), plus the TV forms TheDiscDB's catalogue uses: disc-2 for a one-season
    // set, s01d02 / season-1-disc-2 for a set spanning seasons.
    [GeneratedRegex(@"^((blu-ray|bluray|bd|4k|uhd|dvd)(-\d+|-s\d{2}d\d{2}|-d\d{2})?|disc-?\d+|s\d{2}d\d{2}|season-\d+-disc-\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ConventionDiscSlug();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonAlphaNumeric();
}
