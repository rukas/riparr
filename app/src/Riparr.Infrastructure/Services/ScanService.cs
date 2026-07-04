using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Hashing;
using Riparr.Core.Matching;
using Riparr.Core.Models;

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
                Episode: m?.DiscDbTitle?.Episode ?? m?.DiscDbTitle?.Item?.Episode);
        }).ToList();

        return new ScanResult(
            DiscName: discInfo.Name,
            Source: release?.Source,
            MediaTitle: release?.MediaItem?.Title,
            Year: release?.MediaItem?.Year,
            ReleaseFullTitle: release?.Release?.FullTitle,
            CoverUrl: release?.ImageUrl,
            MatchedDiscIndex: mapping.MatchedDiscIndex,
            DiscCount: release?.Release?.Discs.Count ?? 0,
            MediaFolder: mapping.MediaFolder,
            Titles: titles,
            Messages: discInfo.Errors,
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
            Identified: identified,
            // Prefer the matched DiscDB disc's format; otherwise the physical structure we just read is
            // authoritative (BDMV → Blu-ray, VIDEO_TS → DVD) — the old source-file heuristic mis-tagged
            // DVDs as Blu-ray when it fell through.
            DiscFormat: matchedDisc?.Format ?? FormatFromStructure(structure),
            ReleaseDiscs: releaseDiscs);
    }

    private static string? FormatFromStructure(DiscStructure? structure) => structure?.MediaType switch
    {
        DiscMediaType.BluRay => "Blu-ray",
        DiscMediaType.UhdBluRay => "4K UHD",
        DiscMediaType.Dvd => "DVD",
        _ => null,
    };
}
