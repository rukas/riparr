using Microsoft.Extensions.Options;
using Ripper.Core.Abstractions;
using Ripper.Core.Configuration;
using Ripper.Core.Hashing;
using Ripper.Core.Matching;
using Ripper.Core.Models;

namespace Ripper.Infrastructure.Services;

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
    IOptionsMonitor<RipperOptions> options)
{
    public async Task<ScanResult> ScanAsync(int driveIndex, string? upc, int discIndex = 0, CancellationToken ct = default)
    {
        // 1. Content hash from the on-disc structure (best-effort; tier is known broken server-side).
        var structure = await drives.ReadDiscStructureAsync(driveIndex, ct);
        var contentHash = structure is not null ? DiscContentHasher.ComputeHash(structure.Files) : "";

        // 2. MakeMKV scan -> parsed titles.
        var scan = await makeMkv.ScanDiscAsync(driveIndex, options.CurrentValue.MakeMkv.MinLengthSeconds, ct);
        var discInfo = scan.DiscInfo;
        discInfo.ContentHash = contentHash;

        // 3. Resolve the release (content hash -> UPC -> Amazon -> label).
        var release = await resolver.ResolveAsync(upc, discInfo, driveIndex, ct);

        // 4. Map DiscDB titles to local titles + Plex filenames. No cross-disc main-feature dedup
        //    here: we're scanning the one inserted disc, so HighestOnly would wrongly drop *this*
        //    disc's main feature when a higher-res copy exists on another disc of the release. That
        //    dedup belongs to the multi-disc queue (Phase 5), which sees the whole release at once.
        var mapping = TitleMapper.GetDiscTitleMapping(
            discInfo, release, discIndex, namingOptions: options.CurrentValue.Naming);
        var mappedByIndex = mapping.Titles.ToDictionary(t => t.Index);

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
                SourceFile: lt.SourceFile);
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
            RawMakeMkvOutput: scan.RawOutput);
    }
}
