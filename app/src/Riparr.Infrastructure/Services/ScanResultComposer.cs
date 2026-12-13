using Riparr.Core.Configuration;
using Riparr.Core.Evidence;
using Riparr.Core.Matching;
using Riparr.Core.Models;
using Riparr.Core.Tracks;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Builds the <see cref="ScanResult"/> for a disc from its parsed MakeMKV structure and the resolved
/// release: maps DiscDB titles onto the local titles (Plex names), merges the mapping back over every
/// local title (so unmatched titles still appear, suggested-skip), and carries the release identity for
/// the contribute hand-off. Shared by the live scan (<see cref="ScanService"/>) and the background DiscDB
/// re-check (<see cref="DiscDbRecheckService"/>, which has no physical disc), so a re-identified release
/// merges exactly the data a fresh scan would have produced.
/// </summary>
internal static class ScanResultComposer
{
    /// <param name="structure">The on-disc structure, when it was read - the format fallback for an
    /// unmatched disc. Null for the re-check (the disc is long gone).</param>
    /// <param name="upc">A user-typed UPC, used when the resolved release carries none.</param>
    /// <param name="preferredLanguages">Preferred audio languages (comma/space separated); picks which
    /// region variant of a title the playlist graph keeps.</param>
    public static ScanResult Compose(
        DiscInfo discInfo,
        ReleaseResult? release,
        string rawLog,
        int discIndex,
        NamingOptions naming,
        DiscStructure? structure = null,
        string? upc = null,
        string? preferredLanguages = null)
    {
        // No cross-disc main-feature dedup here: this is one disc, so HighestOnly would wrongly drop
        // *this* disc's main feature when a higher-res copy exists on another disc of the release. That
        // dedup belongs to the multi-disc queue, which sees the whole release at once.
        var mapping = TitleMapper.GetDiscTitleMapping(discInfo, release, discIndex, namingOptions: naming);
        var mappedByIndex = mapping.Titles.ToDictionary(t => t.Index);
        // Always computed (cheap, local): Settings → Features decides whether it's shown and used, so a
        // switch flipped while a scan is on screen takes effect without rescanning.
        var roles = PlaylistGraph.Classify(discInfo.Titles, TrackSelector.ParseLanguages(preferredLanguages));

        // Track fork: a real TheDiscDB release means we know the disc list + per-title names (Track A).
        var identified = release?.Source == ReleaseSource.DiscDb;
        var matchedDisc = release?.Release?.Discs.FirstOrDefault(d => d.Index == mapping.MatchedDiscIndex);
        var releaseDiscs = release?.Release?.Discs
            .Select(d => new ReleaseDiscSummary(d.Index, d.Name, d.Format))
            .ToList() ?? [];

        // One row per local title, carrying the resolved name where one matched.
        var titles = discInfo.Titles.Select(lt =>
        {
            mappedByIndex.TryGetValue(lt.Index, out var m);
            var isMapped = m?.DiscDbTitle is not null; // generic Title_NN rows aren't "mapped"
            return new ScanTitle(
                LocalIndex: lt.Index,
                Duration: lt.Duration,
                DisplaySize: lt.DisplaySize,
                Size: lt.Size,
                ResolvedName: m?.FileName,
                DiscDbName: m?.DiscDbTitle?.Item?.Title ?? m?.DiscDbTitle?.Description,
                ItemType: m?.DiscDbTitle?.ItemType,
                MatchTier: m?.MatchTier,
                IsMapped: isMapped,
                SuggestedKeep: isMapped, // default keep DiscDB-mapped items, skip the rest
                SourceFile: lt.SourceFile,
                Season: m?.DiscDbTitle?.Season ?? m?.DiscDbTitle?.Item?.Season,
                Episode: m?.DiscDbTitle?.Episode ?? m?.DiscDbTitle?.Item?.Episode,
                Tracks: BuildScanTracks(lt, m?.DiscDbTitle),
                MovieFolder: m?.MovieFolder,
                Role: roles.GetValueOrDefault(lt.Index),
                // Blu-ray only: a DVD's comment is just its VTS/PGC id ("B1"), not a useful label.
                Comment: string.IsNullOrEmpty(lt.Comment) || string.IsNullOrEmpty(lt.SourceFile) ? null : lt.Comment);
        }).ToList();

        // A box set headline shows the set's name/year (the per-movie identities ride in the title
        // paths); its TMDB id is ambiguous across N movies, so the contribute hand-off gets none.
        var isBoxset = release?.IsBoxset == true;

        return new ScanResult(
            DiscName: discInfo.Name,
            Source: release?.Source,
            MediaTitle: isBoxset
                ? release?.Release?.Boxset?.Title ?? release?.Release?.Title
                : release?.MediaItem?.Title,
            Year: isBoxset ? release?.Release?.Year : release?.MediaItem?.Year,
            ReleaseFullTitle: release?.Release?.FullTitle,
            CoverUrl: release?.ImageUrl,
            MatchedDiscIndex: mapping.MatchedDiscIndex,
            DiscCount: release?.Release?.Discs.Count ?? 0,
            MediaFolder: mapping.MediaFolder,
            Titles: titles,
            Messages: [.. discInfo.Errors, .. mapping.Warnings, .. UpcNote(release, upc)],
            DiscInfo: discInfo,
            RawMakeMkvOutput: rawLog,
            // Carry release identifiers for the contribute-to-TheDiscDB hand-off. Prefer the resolved
            // release's UPC, falling back to whatever the user typed into the scan form.
            Upc: release?.Release?.Upc ?? upc,
            Asin: release?.Release?.Asin,
            RegionCode: release?.Release?.RegionCode,
            Locale: release?.Release?.Locale,
            ReleaseTitle: release?.Release?.Title ?? release?.Release?.FullTitle,
            ReleaseSlug: release?.Release?.Slug,
            DiscSlug: matchedDisc?.Slug,
            ReleaseDate: release?.Release?.ReleaseDate,
            MediaType: release?.MediaItem?.Type,
            TmdbId: isBoxset ? null : release?.MediaItem?.Externalids?.Tmdb,
            Identified: identified,
            // Prefer the matched DiscDB disc's format; otherwise the physical structure we just read is
            // authoritative (BDMV → Blu-ray, VIDEO_TS → DVD) - the old source-file heuristic mis-tagged
            // DVDs as Blu-ray when it fell through.
            DiscFormat: matchedDisc?.Format ?? FormatFromStructure(structure) ?? FormatFromMakeMkv(discInfo),
            ReleaseDiscs: releaseDiscs,
            IsBoxset: isBoxset,
            MatchedBy: identified ? MatchedBy(discInfo, release!, matchedDisc, upc) : null);
    }

    // The disc's fingerprint is in the entry; else a typed UPC is the release's; else its title layout.
    private static string MatchedBy(DiscInfo discInfo, ReleaseResult release, Core.Models.DiscDbDisc? matchedDisc, string? typedUpc)
    {
        var discs = release.Release?.Discs ?? [];
        if (!string.IsNullOrEmpty(discInfo.ContentHash)
            && discs.Any(d => string.Equals(d.ContentHash, discInfo.ContentHash, StringComparison.OrdinalIgnoreCase)))
            return "Matched by its disc fingerprint";
        if (!string.IsNullOrWhiteSpace(typedUpc) && Core.Releases.UpcCode.Same(release.Release?.Upc, typedUpc))
            return $"Matched by UPC {typedUpc.Trim()}";
        return matchedDisc is not null
            ? $"Matched by its titles ({DiscLayoutMatcher.Score(discInfo.Titles, matchedDisc).Describe()})"
            : "Matched by its titles";
    }

    // A UPC the user typed that differs from the matched release's (beyond 12- vs 13-digit forms): worth a
    // look on the box, and a catalogue typo is worth reporting to TheDiscDB.
    private static IEnumerable<string> UpcNote(ReleaseResult? release, string? typedUpc)
    {
        if (release?.Source == ReleaseSource.DiscDb && release.Release?.Upc is { Length: > 0 } catalogued
            && !string.IsNullOrWhiteSpace(typedUpc) && !Core.Releases.UpcCode.Same(catalogued, typedUpc))
        {
            yield return $"TheDiscDB lists this release's UPC as {catalogued}, but you entered {typedUpc.Trim()}. " +
                         "If your box says yours, TheDiscDB's is probably a typo.";
        }
    }

    // When the disc's folders couldn't be read, MakeMKV's "DVD disc" is just as definitive. Its "Blu-ray
    // disc" isn't (it can't tell BD from 4K UHD), so that stays a guess rather than overriding the user's pick.
    private static string? FormatFromMakeMkv(DiscInfo discInfo) => discInfo.Type == "DVD" ? "DVD" : null;

    private static string? FormatFromStructure(DiscStructure? structure) => structure?.MediaType switch
    {
        DiscMediaType.BluRay => "Blu-ray",
        DiscMediaType.UhdBluRay => "4K UHD",
        DiscMediaType.Dvd => "DVD",
        _ => null,
    };

    // Flatten the parsed SINFO tracks for the Review grid, merging in TheDiscDB's catalogued track
    // names when the title matched. DiscDB's track list comes from the same MakeMKV logs, so its
    // tracks line up with ours by type + position within that type (its Index numbering is the
    // uploader's whole-title stream order, which may or may not include the video stream - matching
    // within type sidesteps that ambiguity).
    private static IReadOnlyList<ScanTrack>? BuildScanTracks(LocalTitle lt, DiscDbTitle? dbTitle)
    {
        if (lt.Tracks.Count == 0) return null;

        var dbByType = (dbTitle?.Tracks ?? [])
            .GroupBy(NormalizeTrackType)
            .ToDictionary(g => g.Key, g => g.ToList());
        var seenPerType = new Dictionary<TrackType, int>();

        return lt.Tracks.Select(t =>
        {
            var ordinal = seenPerType.GetValueOrDefault(t.Type);
            seenPerType[t.Type] = ordinal + 1;
            var db = dbByType.TryGetValue(t.Type, out var list) && ordinal < list.Count ? list[ordinal] : null;
            var dbName = db?.Name ?? db?.Description;

            return new ScanTrack(
                Index: t.Index,
                Type: t.Type,
                Display: DisplayFor(t),
                Lang: TrackSelector.LanguageKey(t),
                LangDisplay: !string.IsNullOrWhiteSpace(t.LangName) ? t.LangName
                    : !string.IsNullOrWhiteSpace(t.LangCode) ? t.LangCode : "Unknown",
                IsCommentary: t.IsCommentary,
                IsDescriptive: t.IsDescriptiveAudio,
                // "core" is an audio concept (the embedded lossy stream); on subtitles the same derived-
                // stream flag just means "forced-only", which is surfaced by IsForced instead.
                IsCore: t.Type == TrackType.Audio && t.IsDerivedStream,
                IsForced: t.IsForcedSubtitle,
                DiscDbName: string.IsNullOrWhiteSpace(dbName) ? null : dbName);
        }).ToList();
    }

    private static TrackType NormalizeTrackType(DiscDbTrack t) =>
        (t.Type ?? "").ToLowerInvariant() switch
        {
            "video" => TrackType.Video,
            "audio" => TrackType.Audio,
            var s when s.StartsWith("sub") => TrackType.Subtitles,
            _ => TrackType.Unknown,
        };

    // Prefer MakeMKV's own tree caption (what the GUI shows); otherwise compose from parts.
    private static string DisplayFor(LocalTrack t)
    {
        if (!string.IsNullOrWhiteSpace(t.TreeInfo)) return t.TreeInfo;

        var parts = new List<string>();
        if (!string.IsNullOrEmpty(t.CodecShort)) parts.Add(t.CodecShort);
        if (t.Type == TrackType.Video && !string.IsNullOrEmpty(t.VideoSize)) parts.Add(t.VideoSize);
        if (!string.IsNullOrEmpty(t.ChannelLayout)) parts.Add(t.ChannelLayout);
        else if (t.Channels is int ch) parts.Add($"{ch}ch");
        if (!string.IsNullOrEmpty(t.LangName)) parts.Add(t.LangName);
        else if (!string.IsNullOrEmpty(t.LangCode)) parts.Add(t.LangCode);
        if (!string.IsNullOrEmpty(t.Name)) parts.Add($"“{t.Name}”");
        return parts.Count > 0 ? string.Join(" ", parts) : $"Track {t.Index}";
    }
}
