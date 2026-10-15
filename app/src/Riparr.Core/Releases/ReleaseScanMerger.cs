using Riparr.Core.Contribution;
using Riparr.Core.Models;

namespace Riparr.Core.Releases;

/// <summary>
/// Pure scan→release merge logic: decides whether a scan belongs to a carried release, folds the scan's
/// identity onto the release, and adds/updates the disc (keyed by content hash) with its titles — preserving
/// the user's saved contribution naming and prior rip outcomes across a re-scan. Extracted out of
/// <c>SessionState</c> so the merge rules are unit-testable (SessionState keeps only the lookup/persist
/// orchestration). Pure + deterministic.
/// </summary>
/// <summary>How <see cref="ReleaseScanMerger.Merge"/> treats an already-ripped title's naming fields.</summary>
public enum ScanMergeMode
{
    /// <summary>A live disc scan: a ripped title keeps its prior naming even on an identified scan,
    /// so a re-scan can't churn names/inclusion under files already on disk.</summary>
    Scan,

    /// <summary>A background DiscDB re-check of a release whose titles were ripped unidentified:
    /// the catalogue's per-title names must land on the ripped titles (that's the whole point), so
    /// DiscDB naming wins wherever it has a name — while inclusion, output filenames, and rip
    /// outcomes are still preserved.</summary>
    DiscDbRecheck,
}

public static class ReleaseScanMerger
{
    /// <summary>
    /// Whether a carried release can accept this scan as the same set (else the caller should fork to a
    /// lookup by identity / content hash / a new release). The carried release is only a <em>hint</em>:
    /// accept a re-scan of a known disc; accept when both scan and release are unidentified (an explicit
    /// "add another disc" assertion); accept a matched scan whose UPC/ASIN matches the release; otherwise
    /// reject, so scanning an unrelated disc mid-set doesn't get appended to the wrong release.
    /// </summary>
    public static bool CanAccept(Release release, ScanResult scan)
    {
        if (release.FindDisc(scan.DiscInfo.ContentHash) is not null) return true;
        if (!scan.Identified && !release.Identified) return true;
        if (scan.Identified && IdentityMatches(release, scan)) return true;
        return false;
    }

    /// <summary>
    /// Whether a disc TheDiscDB doesn't know should join <paramref name="release"/> because they share a
    /// UPC (the box's barcode, typed on the drive card): the discs of one boxed set carry the same barcode.
    /// Only a release that's still being built: not in TheDiscDB (that one has its own discs) and not
    /// promoted yet. The Review screen says so and lets the user keep the disc separate.
    /// </summary>
    public static bool JoinsBySameUpc(Release release, ScanResult scan) =>
        !scan.Identified
        && !string.IsNullOrWhiteSpace(scan.Upc)
        && string.Equals(release.Upc?.Trim(), scan.Upc.Trim(), StringComparison.OrdinalIgnoreCase)
        && !release.Identified
        && release.PromotedAt is null
        && release.FindDisc(scan.DiscInfo.ContentHash) is null;

    private static bool IdentityMatches(Release release, ScanResult scan) =>
        (!string.IsNullOrWhiteSpace(scan.Upc) && string.Equals(release.Upc, scan.Upc, StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrWhiteSpace(scan.Asin) && string.Equals(release.Asin, scan.Asin, StringComparison.OrdinalIgnoreCase));

    /// <summary>Apply a scan onto the release: fold in identity, add/update the disc keyed by content hash,
    /// assign its 1-based disc number, and (re)build its titles. Returns the affected disc.</summary>
    public static ReleaseDisc Merge(Release release, ScanResult scan, ScanMergeMode mode = ScanMergeMode.Scan)
    {
        ApplyScanIdentity(release, scan);

        var hash = scan.DiscInfo.ContentHash;
        var disc = release.FindDisc(hash);

        // Prefer the content-hash-matched catalogue slot; for an existing disc keep its current number
        // (a re-scan must not renumber a Track B disc to max+1); else let the planner pick.
        var preferredSlot = scan.MatchedDiscIndex is int mi
            ? CatalogDiscNumber.For(mi, scan.ReleaseDiscs?.Select(d => d.Index) ?? [])
            : disc?.DiscNumber;
        var usedSlots = release.Discs.Where(d => d != disc).Select(d => d.DiscNumber);
        var discNumber = RipSetPlanner.AssignDiscNumber(preferredSlot, scan.Identified ? scan.DiscCount : null, usedSlots);

        var existing = disc is not null;
        if (disc is null)
        {
            disc = new ReleaseDisc();
            release.Discs.Add(disc);
        }
        PopulateDisc(disc, scan, discNumber, existing, mode);
        return disc;
    }

    // Fold release-level identity from the scan. An identified (DiscDB-matched) scan is authoritative:
    // non-null scan values overwrite, so a matched re-scan can correct identity that an earlier unmatched
    // scan seeded. An unidentified scan is first-write-wins (??=) so a later label-only disc of a set
    // doesn't wipe disc 1's resolved title. MediaFolder is set only when empty in both cases (a Track B
    // "part of a set" folder is user-owned and must not be clobbered).
    private static void ApplyScanIdentity(Release release, ScanResult scan)
    {
        release.Identified |= scan.Identified;
        if (scan.Identified)
        {
            if (scan.DiscCount > 0) release.CatalogDiscCount = scan.DiscCount;
            release.MediaTitle = scan.MediaTitle ?? release.MediaTitle;
            release.Year = scan.Year ?? release.Year;
            release.Upc = scan.Upc ?? release.Upc;
            release.Asin = scan.Asin ?? release.Asin;
            release.RegionCode = scan.RegionCode ?? release.RegionCode;
            release.Locale = scan.Locale ?? release.Locale;
            release.ReleaseTitle = (scan.ReleaseTitle ?? scan.ReleaseFullTitle) ?? release.ReleaseTitle;
            release.ReleaseSlug = scan.ReleaseSlug ?? release.ReleaseSlug;
            release.ReleaseDate = scan.ReleaseDate ?? release.ReleaseDate;
            release.CoverUrl = scan.CoverUrl ?? release.CoverUrl;
            release.Source = scan.Source ?? release.Source;
            release.MediaType = scan.MediaType ?? release.MediaType;
            release.TmdbId = scan.TmdbId ?? release.TmdbId;
        }
        else
        {
            release.MediaTitle ??= scan.MediaTitle;
            release.Year ??= scan.Year;
            release.Upc ??= scan.Upc;
            release.Asin ??= scan.Asin;
            release.RegionCode ??= scan.RegionCode;
            release.Locale ??= scan.Locale;
            release.ReleaseTitle ??= scan.ReleaseTitle ?? scan.ReleaseFullTitle;
            release.ReleaseSlug ??= scan.ReleaseSlug;
            release.ReleaseDate ??= scan.ReleaseDate;
            release.CoverUrl ??= scan.CoverUrl;
            release.Source ??= scan.Source;
            release.MediaType ??= scan.MediaType;
            release.TmdbId ??= scan.TmdbId;
        }
        if (string.IsNullOrEmpty(release.MediaFolder)) release.MediaFolder = scan.MediaFolder;
    }

    // (Re)build a disc's structure + titles from the scan. Rip-outcome fields (RipStatus/Error/OutputPath)
    // are always preserved. For an unidentified re-scan the user's saved contribution fields (name/type/
    // season/episode/included/output filename) also win over the fresh scan defaults, so a re-scan can't
    // wipe naming the user did on /contributions. For an identified scan DiscDB is authoritative for those —
    // EXCEPT for a title that already produced a rip on disk: its prior inclusion/naming is kept too, so a
    // re-scan of an already-ripped disc can't "un-include" its titles and make a fully-ripped disc read
    // back as not-ripped (DeriveDiscState only counts included titles). In DiscDbRecheck mode the ripped
    // exception is narrowed: inclusion/output filename/rip outcomes are still kept, but catalogue naming
    // (DiscDbName/Type/Season/Episode) overrides wherever DiscDB has a name — otherwise a release ripped
    // before it existed upstream could never pick up its names.
    private static void PopulateDisc(ReleaseDisc disc, ScanResult scan, int discNumber, bool existing, ScanMergeMode mode)
    {
        var info = scan.DiscInfo;
        var local = info.Titles.ToDictionary(lt => lt.Index);
        var prior = disc.Titles.ToDictionary(t => t.Index);

        disc.DiscNumber = discNumber;
        disc.DiscName = !string.IsNullOrWhiteSpace(info.Name) ? info.Name : $"Disc {discNumber}";
        // A detected format (DiscDB's, or the physical structure incl. the index.bdmv UHD probe) is
        // definitive for DVD / Blu-ray / 4K UHD, so it always wins — including over a stale guess an
        // older scan stored. Only when the scan couldn't detect one does a re-scan preserve the saved
        // value (which may carry a user correction made for exactly such an undetectable disc); a first
        // scan falls back to the source-file heuristic.
        if (scan.DiscFormat is { Length: > 0 } detected)
            disc.Format = detected;
        else if (!existing)
            disc.Format = ContributionPlanBuilder.GuessFormat(info);
        // Slug is DiscDB's (authoritative on a matched scan) or user-entered; blank means "derive the
        // convention default at contribution time". Old bare-format auto-slugs count as blank so they
        // pick up the new defaults instead of masquerading as user input.
        if (scan.Identified && scan.DiscSlug is { Length: > 0 } discSlug)
            disc.Slug = discSlug;
        else if (ContributionPlanBuilder.IsLegacyAutoSlug(disc.Slug))
            disc.Slug = "";
        disc.ContentHash = info.ContentHash;
        disc.RawLog = scan.RawMakeMkvOutput;
        disc.DiscInfo = info;
        // A re-scan that couldn't read the filesystem (unmounted in Docker) keeps what an earlier one found.
        disc.Hints = scan.Hints ?? disc.Hints;
        disc.Titles = scan.Titles.Select(st =>
        {
            prior.TryGetValue(st.LocalIndex, out var old);
            local.TryGetValue(st.LocalIndex, out var lt);
            var oldRipped = old is not null
                && (old.RipStatus == RipJobStatus.Completed || !string.IsNullOrEmpty(old.OutputPath));
            var keepPrior = old is not null && (!scan.Identified || oldRipped);
            var takeCatalogNames = !keepPrior
                || (mode == ScanMergeMode.DiscDbRecheck && scan.Identified && !string.IsNullOrWhiteSpace(st.DiscDbName));
            return new ReleaseTitle
            {
                Index = st.LocalIndex,
                Duration = st.Duration,
                DisplaySize = st.DisplaySize,
                Size = st.Size,
                Chapters = lt?.Chapters ?? 0,
                SourceFile = st.SourceFile,
                SegmentMap = lt?.SegmentMap ?? "",
                Included = keepPrior ? old!.Included : st.SuggestedKeep,
                OutputFileName = keepPrior ? old!.OutputFileName ?? st.ResolvedName : st.ResolvedName,
                DiscDbName = takeCatalogNames ? st.DiscDbName : old!.DiscDbName,
                Type = takeCatalogNames ? st.ItemType ?? "Extra" : old!.Type,
                Season = takeCatalogNames ? st.Season : old!.Season,
                Episode = takeCatalogNames ? st.Episode : old!.Episode,
                RipStatus = old?.RipStatus ?? RipJobStatus.Queued,
                Error = old?.Error,
                OutputPath = old?.OutputPath,
                TrackSummary = old?.TrackSummary,
                // A ripped title's split (and what was learned to propose it) is about its file, not the scan.
                ChapterStarts = oldRipped ? old!.ChapterStarts : null,
                SplitProposal = oldRipped ? old!.SplitProposal : null,
                Parts = oldRipped ? old!.Parts : [],
            };
        }).ToList();
    }
}
