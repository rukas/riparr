using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Hashing;
using Riparr.Core.Matching;
using Riparr.Core.Models;
using Riparr.Core.Tracks;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Orchestrates a disc scan for the Review UI: read the disc structure → content hash → MakeMKV scan
/// → resolve the release → detect a cross-disc main-feature duplicate → map titles to Plex names →
/// merge the mapping back over every local title (so unmatched titles still appear, suggested-skip).
/// This is the app-layer composition of the Phase 1 logic and the infrastructure clients.
/// </summary>
public sealed class ScanService(
    IDriveService drives,
    IMakeMkvClient makeMkv,
    ReleaseResolver resolver,
    IOptionsMonitor<RiparrOptions> options)
{
    public async Task<ScanResult> ScanAsync(int driveIndex, string? upc, int discIndex = 0, CancellationToken ct = default)
    {
        // 1. Content hash from the on-disc structure (best-effort; tier is known broken server-side).
        var structure = await drives.ReadDiscStructureAsync(driveIndex, ct);
        var contentHash = structure is not null ? DiscContentHasher.ComputeHash(structure.Files) : "";

        // 2. MakeMKV scan -> parsed titles.
        var scan = await makeMkv.ScanDiscAsync(driveIndex, options.CurrentValue.MakeMkv.MinLengthSeconds, ct);
        var discInfo = scan.DiscInfo;

        // No titles means the disc was never really read — e.g. the tray was opened mid-scan, or the disc
        // is blank/unreadable. Fail loudly so the UI shows a scan error instead of dropping into an empty
        // Review screen and persisting a phantom release with no details. Surface any MakeMKV messages.
        if (discInfo.Titles.Count == 0)
        {
            var detail = discInfo.Errors is { Count: > 0 } errs ? " " + string.Join(" ", errs) : "";
            throw new InvalidOperationException(
                "No titles were found on the disc. Make sure a disc is inserted and the tray is closed, then scan again."
                + detail);
        }
        // Fall back to a structure-derived pseudo-hash when the on-disc structure couldn't be read (empty
        // hash) but we still parsed titles — so the disc can be located on the Release for rip write-back
        // and a re-scan doesn't append a duplicate disc.
        discInfo.ContentHash = !string.IsNullOrEmpty(contentHash)
            ? contentHash
            : discInfo.Titles.Count > 0 ? DiscContentHasher.ComputeStructureHash(discInfo.Titles) : "";

        // 3. Resolve the release (content hash -> UPC -> Amazon -> label).
        var release = await resolver.ResolveAsync(upc, discInfo, driveIndex, ct);

        // 4. Map DiscDB titles to local titles + Plex filenames. No cross-disc main-feature dedup
        //    here: we're scanning the one inserted disc, so HighestOnly would wrongly drop *this*
        //    disc's main feature when a higher-res copy exists on another disc of the release. That
        //    dedup belongs to the multi-disc queue (Phase 5), which sees the whole release at once.
        var mapping = TitleMapper.GetDiscTitleMapping(
            discInfo, release, discIndex, namingOptions: options.CurrentValue.Naming);
        var mappedByIndex = mapping.Titles.ToDictionary(t => t.Index);

        // Track fork: a real TheDiscDB release means we know the disc list + per-title names (Track A).
        var identified = release?.Source == ReleaseSource.DiscDb;

        // For an identified match, probe the destination library folder so the Review screen can warn
        // that this title may already be in the library (a re-rip would otherwise silently merge in with
        // " (2)" filenames). Only meaningful for Track A — unmatched discs stage under identify and get a
        // library folder only at Promote time. Series vs movie mirrors MediaNamer's DiscDB vocabulary.
        var (existsInLibrary, libraryFolderPath) =
            ProbeLibraryFolder(identified, release?.MediaItem?.Type, mapping.MediaFolder);
        var matchedDisc = release?.Release?.Discs.FirstOrDefault(d => d.Index == mapping.MatchedDiscIndex);
        var releaseDiscs = release?.Release?.Discs
            .Select(d => new ReleaseDiscSummary(d.Index, d.Name, d.Format))
            .ToList() ?? [];

        // 6. Merge: one row per local title, carrying the resolved name where one matched.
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
                MovieFolder: m?.MovieFolder);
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
            Messages: [.. discInfo.Errors, .. mapping.Warnings],
            DiscInfo: discInfo,
            RawMakeMkvOutput: scan.RawOutput,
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
            // authoritative (BDMV → Blu-ray, VIDEO_TS → DVD) — the old source-file heuristic mis-tagged
            // DVDs as Blu-ray when it fell through.
            DiscFormat: matchedDisc?.Format ?? FormatFromStructure(structure),
            ReleaseDiscs: releaseDiscs,
            IsBoxset: isBoxset,
            ExistsInLibrary: existsInLibrary,
            LibraryFolderPath: libraryFolderPath);
    }

    // Returns whether the resolved release's library folder already exists on disk, and its full path.
    // No-op (false) unless the scan matched a real release and produced a media folder name.
    private (bool Exists, string? Path) ProbeLibraryFolder(bool identified, string? mediaType, string mediaFolder)
    {
        if (!identified || string.IsNullOrWhiteSpace(mediaFolder))
            return (false, null);

        var output = options.CurrentValue.Output;
        var isSeries = mediaType is "TV" or "Series";
        var root = Path.GetFullPath(isSeries ? output.SeriesPath : output.MoviesPath);
        var full = Path.Combine(root, mediaFolder);
        return (Directory.Exists(full), full);
    }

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
    // uploader's whole-title stream order, which may or may not include the video stream — matching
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
